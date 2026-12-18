# 2026-12-06 系统音频优化测量

基线为 `main` 上的 `c6bb55ac`。同一 Windows 主机（构建 26300）运行 Release x64、.NET 11 和 Xiph libopus 1.6.1。编解码基准在内存中往返 3,000 个 20 ms 立体声帧，相当于 60 秒生成信号。每声道使用不同频率，并在中点模拟静音恢复。Opus 从两个预生成的 10 ms PCM 块拼包。自动码率测试在最后四分之一由 128 升至 192 kbit/s，使用原编码器。

| 模式 | 应用层 kbit/s | CPU 毫秒 | 托管分配字节 |
| --- | ---: | ---: | ---: |
| PCM | 1,552.0 | 15.6 | 24,002,360 |
| Opus 64 | 74.0 | 265.6 | 12,025,184 |
| Opus 128 | 138.1 | 500.0 | 12,036,448 |
| Opus 256 | 266.2 | 562.5 | 12,024,000 |
| Opus 自动测试步进 | 154.1 | 437.5 | 12,024,000 |

标准档的应用层码率下降 91.1%，节省流量档下降 95.2%。数字含应用音频头，不含 TLS/QUIC、IP、视频或心跳。CPU 为单进程的编码、协议往返和解码总 CPU 时间。托管分配量为累计分配，进程驻留内存、设备播放延迟和听感需要同条件实机测试。单次快照受进程预热和系统调度影响。

## Windows 传输回环

| 起始音频载体 | 故障到收到首个恢复包 |
| --- | ---: |
| PCM/TCP | 144.1 ms |
| Opus/TCP | 96.8 ms |
| Opus/QUIC Datagram | 2,017.9 ms |
| Opus/QUIC Stream | 20.9 ms |
| UDP 建链失败后 Opus/TCP | 100.5 ms |

这五项各测量一次。Datagram 夹具只丢弃音频包，包含两秒静默检测阈值。复核运行测得 2,011.4 ms。测试确认视频仍使用相同 QUIC 连接，并收到原控制流的 Pong。其余测试断开相应音频流，等待一次性票据重绑。UDP 不可用一项先注入 UDP 建链失败，再测独立 TCP 音频重连。数字从注入故障到收到应用包，扬声器开始播放的时间需要另测。

Windows 完整套件通过 20,048 项，专项音频套件通过 542 项，Windows 模拟端点流测试通过 16 项。WPF Viewer/Host 回环还验证了音量、静音清理、三次模拟设备切换和设备恢复耗尽后视频继续播放。复用编解码器的麦克风 Opus/TLS 合成回环也通过。确定性缓冲测试注入 1%、3%、5%、10% 缺包，并检查重排、重复、过期、连续丢包后的重置及会话标识。测试通过合成路径验证按序提交及丢包补偿请求，没有物理声音。独立的 Relay 契约验证新票据与 TLS 绑定，真实跨网 P2P、Relay 和文件并发需要专门测量。

## 同会话 Datagram 回升与漂移回归

真实 Windows QUIC 回环先丢弃所有音频 Datagram，再保留黑洞直至首次回升探测失败。可靠音频持续前进。测试清除黑洞后验证 30 秒退避，随后确认六次载荷探测通过才切换，再注入 350、650 和 900 ms 的音频 Datagram 中断。音频保持在同一新流代次。整个测试收到 45 个控制 Pong，视频传输代次为 0，最大收帧间隔为 49 ms。收帧间隔来自软件接收时钟。另一项回环在首次 UDP 建链失败后保留可靠音频，完成新 QUIC 视频连接绑定后自动升级音频，期间收到 9 个控制 Pong。

独立时钟模拟用 20 ms 立体声块运行五分钟，分别施加 ±400 ppm 的采集速率偏差与反向 ±200 ppm 的播放速率偏差，并加入时间戳抖动。输出总量距目标不超过 400 帧，约 8.3 ms 的样本时长。稳定同速率、立体声幅值与不连续后的估计重置也通过。Windows 全量回归 20,058 项，音频协议与播放专项 552 项。Android x64 更新版通过 API 36 模拟器的 Opus/TCP/TLS 到 AudioTrack 写入测试。硬件设备的长期听感、时钟稳定性和物理音画同步仍需实测。

## Android 模拟器

API 36 x86_64 模拟器安装了 Release APK。应用完成真实 Host 审批，使用 Opus/TCP/TLS 接收立体声音频，成功写入 AudioTrack，视频同时提交首帧。测试 APK 含 Opus 与许可，未包含原生 QUIC/ICE 库。Android Datagram、物理扬声器与 ARM64 真机播放仍待实测。通过 `scripts/test-android-emulator.py` 的 `--api 36 --quic-host <Host.dll> --require-opus-audio` 选项可复现，参数中的 Host DLL 须与 Windows Opus 库置于同一目录。

## 分发体积

Windows x64 的 libopus DLL 为 617,472 字节，许可为 1,989 字节。此前已将 libopus 随麦克风功能分发的角色包可以复用同一文件。Android x64 测试 APK 内的 libopus 为 2,007,560 字节，ZIP 压缩后为 796,547 字节，压缩许可为 1,058 字节。同一源码与配置的两份签名 Android x64 APK 分别为 14,823,135 字节（省略 Opus）和 15,622,002 字节（包含 Opus 及许可），相差 798,867 字节。ARM64 和 x64 APK 构建通过。ARM64 的 Opus ELF 通过 16 KiB 对齐检查。Windows 最终安装器整体大小需用正式发布参数对照构建。

## 复现

先构建 Windows 原生组件和 Opus，随后构建解决方案。烟测 Host 的运行目录需要 `opus.dll`。APK 打包见[音频架构说明](../docs/guides/SYSTEM-AUDIO.md)。

```powershell
./scripts/build-native.ps1
./scripts/build-microphone-opus.ps1
$opus = "$PWD/build/opus/codec"
dotnet build RelaxDesk.sln -c Release "-p:RelaxDeskOpusDirectory=$opus"
$hostExe = 'src/RelaxDesk.Host/bin/Release/net11.0-windows/RelaxDesk.Host.exe'
$smoke = 'src/RelaxDesk.Smoke/bin/Release/net11.0-windows/RelaxDesk.Smoke.exe'
Copy-Item "$opus/opus.dll" (Split-Path $hostExe)
dotnet run --project src/RelaxDesk.Tests -c Release -- --audio-core-contracts
& $smoke --audio-stream-contracts
& $smoke $hostExe --audio-recovery-smoke
& $smoke $hostExe --opus-audio-recovery-smoke
& $smoke $hostExe --datagram-audio-recovery-smoke
& $smoke $hostExe --datagram-audio-upgrade-smoke
& $smoke $hostExe --audio-on-recovered-quic-smoke
& $smoke $hostExe --quic-stream-audio-recovery-smoke
& $smoke $hostExe --udp-unavailable-audio-smoke
& $smoke --system-audio-codec-benchmark
```

## 实机验收待补

- 在 Windows Home 双机和 Android 真机分别运行 PCM、Opus 可靠流和 Datagram，覆盖 LAN、P2P、Relay 和移动网络。用同一路径和 workload 对照基础版本，重复执行延时、抖动、乱序和突发丢包，验证 FEC 实际产出、播放间隙及恢复耗时。弱网注入步骤见[弱网测试](../docs/benchmarks/WEAK-NETWORK-TESTING.md)。
- 分别在高码率视频和大文件并发下跑 10 分钟，在不同端点和设备切换下跑 60 分钟。记录缓冲、迟到、PLC/FEC、设备/传输恢复、吞吐、CPU 和内存。
- 用同步视听脉冲、相机及音频回采测量延迟与音画偏差。WASAPI padding、AudioTrack 写入和源/提交时钟估算可用于定位各阶段。
- 依正式发布参数重建相同架构的有/无 Opus 包，测最终包体差值。
