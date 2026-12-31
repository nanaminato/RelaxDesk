# 性能基准与复测方法

先确定要回答的问题，再选择测量方法。项目文档只汇总验收结果和未测试范围。原始日志、包头、资源曲线和逐轮采样留在测试输出目录。

| 要检查什么 | 方法 | 判断依据 |
| --- | --- | --- |
| 操作后多久看到响应 | [输入到发光采样](acceptance/PHYSICAL-ACCEPTANCE.md#mstsc-输入到发光采样) | 同画面记录开关触发与屏幕响应，分开统计键盘、鼠标及超时 |
| Intel 编码路径、码率切换和弱网恢复 | [D3D11、FFmpeg QSV 与原生 oneVPL](benchmarks/INTEL-D3D11.md) | 同画面比较编码耗时、解码释放、文字误差、冻结与恢复，记录实际码率和换路 |
| 滚动和文字清晰度 | [双机办公负载](benchmarks/BENCHMARK-COLLECTION.md#repeatable-office-motion-across-two-windows-pcs) | 固定文字、滚动速度和缩放，对比实际提交率、间隔、重复帧、边缘和色差 |
| 静止残留与滚动中的周期性模糊 | [分组实验与本机探针](benchmarks/PERIODIC-VIDEO-BLUR.md) | 按帧序号核对关键帧、后续预测帧、缓冲回读和实际呈现 |
| 视频路径能否恢复 | [弱网测试](benchmarks/WEAK-NETWORK-TESTING.md) | 分别中断 UDP 和全部路径，检查首个可解码帧、实际呈现和按键释放 |
| 文件传输是否影响操作 | [网关测试](acceptance/NETLAB-QOS.md) | 比较同一链路空载和带载时的控制 RTT、排队及吞吐，核对文件内容 |
| 中转镜像能否发布 | [原生并发测试](#中转服务器原生并发测试) | AMD64 和 ARM64 分别检查会话回收、六档并发和持续负载下的交付率、控制延迟 |
| 声音是否连续 | [Android 音频验收](acceptance/ANDROID-AUDIO-ACCEPTANCE.md) | 同会话对齐采集、发送、接收、播放窗口，外部录制验证声画偏差 |

## 对照原则

1. 先测空闲桌面，再分别测文字输入、连续滚动、窗口拖动、视频和文件并发。保持画面内容、分辨率、缩放、刷新率、网络条件和预热时间一致。交替测试两种方案，避免顺序影响。
2. 每组单独计算有效样本的 P50、P95 和超时比例。分开统计采集、编码、排队、传输、解码和呈现，不能把各段 P95 相加。记录实际生效的编码与传输方式，检查两端 CPU、GPU、内存和网络负载。
3. 在支持 RDP 的 Windows Pro 或 Server 上做 [MSTSC 对照](benchmarks/MSTSC-COMPARISON.md)。Windows Home 单独验证共享物理桌面。持续 60 FPS、端到端延迟及相对 MSTSC 的性能仍待测试。
4. 采集 P95 ≤ 5 ms、编解码各 ≤ 8 ms、局域网输入到显示 P95 ≤ 50 ms 是优化目标。合成负载、控制 RTT 和应用提交时间均不能证明物理屏幕达到目标。

## 连接信息中的媒体延迟

Windows Viewer 开启「显示实时连接统计」查看简要数据，在「连接信息」查看明细。Android 在会话工具栏「更多操作」中打开「实时指标」显示浮层，并从同一面板打开「延迟详情」，点「分阶段耗时」展开。读数约每 500 ms 更新，平均值与 P95 按最近 10 秒的有效样本计算。当前媒体读数在 2 秒无新样本后显示 —，平均值仍可保留到窗口到期。RTT 的当前值保留 10 秒。

- 控制心跳测得网络 RTT。客户端声明并由 Host 确认 `media-clock-v1` 后，Host 在请求视频队列统计的 pong-v2 内附加可选的 `VideoQueue.Clock100Ns`，单位为 100 ns，与视频编码前的时间戳及系统音频采集使用相同的单调时钟。未协商时省略该字段，旧端继续使用原有时基。
- 客户端用最近 30 秒内往返时间最短的有效心跳估算时钟偏移，假定上下行用时对称。无有效时钟、负估值或样本过期时显示 —。网络不对称、排队、设备缓冲均会引入误差。
- 视频估值从编码前的 Host 时间戳算到客户端提交画面，加上帧携带的采集耗时。采集可能包含等待桌面更新的时间。排队与传输为扣除编码及收帧至提交耗时后的合计估值。
- 音频估值从源音频时间戳算到首批样本写入，另加 WASAPI 或 AudioTrack 输出队列等待。音画延迟差取音频与最近 250 ms 内最新视频估值之差的绝对值。未测量屏幕发光时间、扬声器实际出声或输入到画面的响应时间。
- 本地回归可运行 `dotnet run --project src/RelaxDesk.Tests -c Release -- --core`，以及 `RelaxDesk.Viewer.exe --statistics-contracts <Host可执行文件> <临时目录>`。Android 在测试会话中检查短按、长按、滚动展开、返回与静音后的读数过期。

## 选路和连接

在 Windows 仓库根目录用 PowerShell 运行。先准备同版原生库，构建 Release Host、Viewer 和带 ICE 的测试程序。将 `$juiceDll` 指向构建的 libjuice。

```powershell
$viewer = Resolve-Path src/RelaxDesk.Viewer/bin/Release/net11.0-windows/RelaxDesk.Viewer.exe
$hostExe = Resolve-Path src/RelaxDesk.Host/bin/Release/net11.0-windows/RelaxDesk.Host.exe
$hostDll = [IO.Path]::ChangeExtension($hostExe.Path, 'dll')
dotnet build src/RelaxDesk.Tests -c Release -p:RelaxDeskIceTests=true
$testsDll = 'src/RelaxDesk.Tests/bin/Release/net11.0/RelaxDesk.Tests.dll'
$juiceDll = Resolve-Path build/ice-libjuice-windows/juice.dll
scripts/measure-adaptive-ice.ps1 -TestsDll $testsDll -HostDll $hostDll -IceLibrary $juiceDll -OutputDirectory build/adaptive-ice-timing -Samples 30
scripts/measure-adaptive-control.ps1 -TestsDll $testsDll -HostApplication $hostExe -OutputDirectory build/adaptive-control-timing -Samples 30
& $viewer --device-manager-contracts $hostExe build/device-manager-verification
& $viewer --device-session-contracts $hostExe build/device-manager-verification
```

ICE 测试把审批到首帧、候选收集、提名、QUIC 就绪和实际切换分开计时。控制通道测试比较保持 Relay 和迁移到直连 TCP 的两组会话。设备库检查需要已登录的桌面、Windows 凭据管理器与当前用户证书存储。

| 测试程序参数 | 检查内容 |
| --- | --- |
| `--relay-background-ice-delay`、`--relay-background-ice-delay-loss`、`--relay-background-ice-network-change` | 延迟、丢包和切网后 TCP 画面是否继续，升级失败时是否恢复 |
| `--relay-direct-control-traffic`、`--relay-direct-control-sequential` | 稳态心跳流量、连续授权、回退和资源释放 |
| `--relay-direct-control-delayed-relay`、`--relay-direct-control-migration` | 中继延迟、直连中断和同会话恢复 |

## 画面、编解码与资源

最小化所有依赖同一视频流的窗口，确认视频暂停、声音继续，恢复后首帧可解码。分别测 TCP、UDP 和静止桌面。

```powershell
& $viewer --video-settings-contracts $hostDll minimize-bandwidth
& $viewer --video-settings-contracts $hostDll minimize-bandwidth-udp
& $viewer --video-settings-contracts $hostDll static
```

使用相同画面对比缓冲池、GOP、码率控制与恒定质量。固定帧率，分别检查实际编码器、关键帧间隔、输出字节、CPU 占用和尾延迟。

```powershell
dotnet run --project src/RelaxDesk.Smoke -c Release -- --media-buffer-contracts
```

```powershell
./scripts/build-native.ps1 -BuildDirectory build/mstsc-gop-native
python scripts/measure-encoder-gop.py build/mstsc-gop-native/Release/RelaxDesk.Native.dll
```

```powershell
./scripts/build-native.ps1 -BuildDirectory build/mstsc-rate-control-native
python scripts/measure-encoder-gop.py build/mstsc-rate-control-native/Release/RelaxDesk.Native.dll --rate-control
```

```powershell
./scripts/build-native.ps1 -BuildDirectory build/mstsc-quality-native
python scripts/measure-encoder-gop.py build/mstsc-quality-native/Release/RelaxDesk.Native.dll --constant-quality
```

### 编码器与画质探针

将可执行文件目录加入当前终端的 PATH，按实际 FFmpeg 路径运行。原生探针和托管进程应使用同版 DLL。

```powershell
RelaxDesk.Host.exe --codec-paced-1080p software
RelaxDesk.Host.exe --codec-paced-1080p hardware
RelaxDesk.Viewer.exe --office-motion-quality software
RelaxDesk.Viewer.exe --office-motion-quality hardware
RelaxDesk.NativeProbe.exe --encoder-slice-probe software
RelaxDesk.NativeProbe.exe --encoder-slice-probe hardware
RelaxDesk.NativeProbe.exe --hdr-shoulder-probe
RelaxDesk.NativeProbe.exe --capture-contracts
RelaxDesk.NativeProbe.exe --codec-capabilities
RelaxDesk.Viewer.exe --office-codec-reference build/office-codec-reference.png
python scripts/measure-office-codecs.py path/to/ffmpeg.exe build/office-codec-reference.png build/office-codec-qsv
python scripts/measure-office-codecs.py path/to/ffmpeg.exe build/office-codec-reference.png build/office-codec-software --backend software
python scripts/measure-office-codecs.py path/to/ffmpeg.exe build/office-codec-reference.png build/office-codec-paced-800k --paced --rate 800000
```

```powershell
dotnet build src/RelaxDesk.Smoke/RelaxDesk.Smoke.csproj -c Release --artifacts-path build/software-h264-probe
$probe = 'build/software-h264-probe/bin/RelaxDesk.Smoke/release/RelaxDesk.Smoke.dll'
dotnet $probe --software-h264-encode-probe '<旧版 RelaxDesk.Native.dll 路径>' pixels
dotnet $probe --software-h264-encode-probe '<新版 RelaxDesk.Native.dll 路径>' pixels
dotnet $probe --software-h264-encode-probe '<旧版 RelaxDesk.Native.dll 路径>' timing
dotnet $probe --software-h264-encode-probe '<新版 RelaxDesk.Native.dll 路径>' timing
```

### 双路 4K H.264 编码

```powershell
dotnet run --project src/RelaxDesk.Viewer -c Release -- --multi-display-encoding-probe software
dotnet run --project src/RelaxDesk.Viewer -c Release -- --multi-display-encoding-probe hardware
```

用 `--independent-display-tls`、`--independent-display-capture` 和 `--independent-display-capture-scaled` 分别检查独立流、真实捕获和缩放。按显示器与画质代次匹配 Host 的 `display_media_metrics` 和 Viewer 的 `display_media_receive`。比较同一会话的 `first_submit_session_ms`，实际屏幕同步需另行测量。

## 系统音频

### 采集与播放计数

连接前开启两端诊断日志，在 Viewer 取消静音，在 Host 连续播放至少 35 秒。分别在两端运行账户的 `%LOCALAPPDATA%\RelaxDesk\logs\host.log` 和 `viewer.log` 中搜索 `audio_frames`。

1. 按 `session_id` 和 `source_window_start_100ns` 对齐两端数据。每个窗口覆盖 Host 源时间轴上的 10 秒，跨窗口的包按样本拆分。流重新附加后，同一阶段和窗口可能出现多条记录，需合计。
2. 选取前后都有记录的完整窗口。阶段进入下一窗口或流结束后才写出计数，首尾窗口可能不完整。停滞期间缺少记录时应等待后续输出。
3. 在 48 kHz 下，连续 10 秒约有 480,000 帧。先比较 Host 的 `captured - silence_suppressed` 与 `sent`，再依次核对 Viewer 的 `received` 和 `wasapi_written`。`late_dropped` 统计音画同步时丢弃的迟到帧。WASAPI 计数表示漂移校正后写入设备缓冲区的帧数，随后清空缓冲区仍可能丢失声音。

Host 的 `send_queue_dropped` 按被丢弃样本的时间戳统计发送队列溢出。`audio_write` 按包首样本归组，提供尝试与失败次数、总耗时、最大耗时（微秒）以及达到 20 ms、50 ms 的次数。总耗时除以尝试次数得到平均写入耗时。计时覆盖包头与载荷的一次流写入或数据报提交，不含采集与编码排队。

### 复测命令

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

使用包含 `opus.dll` 的 Smoke 运行 `--audio-stream-contracts`，确认输出包含 `PASS automatic Opus datagram bitrate, loss and recovery`。测试使用合成采集端和真实 Opus 编码器，覆盖自动音质 128、64、48、32 kbps、最高 30% 丢包补偿参数及恢复。32 和 48 kbps 仅用于运行时自适应，固定音质协商保持不变。缺少原生库时此项会报告跳过。

### 未测试的完整场景

- 在 Windows Home 双机和 Android 真机分别运行 PCM、Opus 可靠流和 Datagram，覆盖 LAN、P2P、Relay 和移动网络。用同一路径和 workload 对照基础版本，重复执行延时、抖动、乱序和突发丢包，验证 FEC 实际产出、播放间隙及恢复耗时。弱网注入步骤见[弱网测试](benchmarks/WEAK-NETWORK-TESTING.md)。
- 分别在高码率视频和大文件并发下跑 10 分钟，在不同端点和设备切换下跑 60 分钟。记录缓冲、迟到、PLC/FEC、设备/传输恢复、吞吐、CPU 和内存。
- 用同步视听脉冲、相机及音频回采测量延迟与音画偏差。WASAPI padding、AudioTrack 写入和源/提交时钟估算可用于定位各阶段。
- 依正式发布参数重建相同架构的有/无 Opus 包，测最终包体差值。

## 中转服务器原生并发测试

[GHCR 工作流](guides/RELAY-DOCKER.md#自动发布)在 AMD64 与 ARM64 的原生 Linux 运行器上分别启动候选镜像和对应架构的 .NET 负载程序。两边使用相同的检查和门槛，逐项独立判定。所有连接都限定在回环地址，运行结束后清理临时容器、证书和数据卷。

### 会话回收与短时吞吐

- 保留一条端到端 TLS 控制会话。另建两个 WSS 会话，验证错误密钥被拒绝、三会话容量已满时不能申请第四个会话。
- 第一组并发传输结束后，关闭其中一个会话，要求在 5 秒内重新取得名额并建立替代会话，再进行第二组传输。每组两路，每路 32 个 8 KiB 数据块，逐块核对内容和序号，每轮共 1 MiB。每组传输开始后通过原控制会话发送一次回显，检查返回内容并记录往返时间。
- 运行至少 60 秒，每轮间隔约 1 秒，每 30 秒检查 Host 续租。首轮计入结果。协议或内容校验失败、采样不足、架构不符或汇总与逐轮数据不一致时判定失败。

以下是会话回收测试的门槛，数值在 [measure.py](../packaging/relay/measure.py) 中定义。每个平台都必须满足所有条件。

| 指标 | 通过条件 | 统计口径 |
| --- | --- | --- |
| 完整轮数 | ≥ 30 | 每轮都完成并发校验、会话替换与两次控制回显 |
| 整体吞吐 | ≥ 0.5 MiB/s | 已核验字节数除以整个测量窗口，包含建连、回收和轮间等待 |
| 传输阶段吞吐 | ≥ 2 MiB/s | 已核验字节数除以两组并发交换的累计实际耗时。每组并行的两路只计一次时间 |
| 单轮 P95 | ≤ 1000 ms | 从本轮申请会话到完成第二组传输和控制回显，不含轮间等待 |
| 控制 RTT P95 | ≤ 200 ms | 从写入原控制通道到收到同一标记，每轮两个样本 |

P50 和 P95 使用最近秩。`docker stats` 至少采样三次，报告容器 CPU 百分比的样本均值及内存采样最大值。资源数据用于诊断，不参与性能阈值比较。负载程序输出的工作集和 CPU 时间只对应负载客户端。测试结果不代表网络带宽上限、客户端输入延迟或生产服务器的最大会话数。

### 分档压力与长时间稳定性

用同一候选镜像和全新数据卷测试，恢复 128 个会话的上限。保留每个 Host 最多 4 个会话的限制和原有请求限流。每档独立建连，所有会话就绪后才计时。[负载程序](../src/RelaxDesk.Tests/Rendezvous/DeviceRelayChecks.Capacity.cs)为每个会话创建独立的 Viewer 密钥，经目录注册和授权后配对两条 WSS 隧道。控制和视频各有一条端到端 TLS 连接。

| 测试 | 同时在线的会话数 | 持续时间 | 回答的问题 |
| --- | --- | --- | --- |
| 分档压力 | 1、8、32、64、96、128 | 每档 15 秒 | 哪些档位能满足相同的单会话负载和延迟要求 |
| 发布前长稳 | 32 | 10 分钟 | 保持同一批会话时，是否出现断线、续租失败或短时停顿 |
| 扩展长稳 | 32 | 每周 60 分钟，手动可选 10、60、120 分钟 | 在更长的时间内检查每个窗口的质量及资源变化 |

每个会话的 Host 每秒发送 16 个 16 KiB 模拟视频块，目标为 **0.25 MiB/s**。Viewer 逐块校验内容并回传序号，同时每秒发起 4 次 32 字节控制回显。各会话错开发送，错过的时隙不补发。每个 Host 每 30 秒续租一次。信令断开、载荷错误、超时或续租失败会中止测试，程序不会重连来掩盖故障。

[capacity.py](../packaging/relay/capacity.py) 按下表检查**每个 15 秒窗口**。任一窗口未通过、会话缺失或采样不足都会阻止发布。长稳阶段沿用同一批连接，只重置窗口计数。

| 指标 | 通过条件 | 统计口径 |
| --- | --- | --- |
| 总交付率 | ≥ 90% | 全部已校验视频块数 ÷（会话数 × 16 × 实际秒数） |
| 最低单会话交付率 | ≥ 80% | 逐会话计算视频交付率，取最低值 |
| 最低控制回显完成率 | ≥ 90% | 逐会话计算已校验回显次数 ÷（4 × 实际秒数），取最低值 |
| 控制 RTT P95 | ≤ 100 ms | 汇集窗口内所有控制回显，按最近秩取值 |

### 读懂容量报告

在 `capacity.json` 中先看 `status` 和 `capacity_floor`。后者是从最低档开始连续通过的最高档。例如 64 档失败时，即使更高档通过，也只报告 32。长稳结果单独看 `soak`，不能把短时通过的会话数当成长稳结果。

- `tiers` 和 `soak` 分别给出各档及长稳的有效吞吐、控制 RTT P95/P99、续租次数和容器资源。`windows` 保留逐窗指标，`failures` 指向未达标的窗口。用 `tier-*.log` 和 `soak.log` 核对逐会话数据。
- `mib_s` 只统计已校验的视频载荷，分母是所有会话就绪后的实际测量时长。128 档目标为 32 MiB/s。公网部署还要分别留足服务器入站和出站带宽，并考虑控制、音频、文件和协议开销。
- `container` 是测量期间的 `docker stats` 样本。CPU 取均值，多核累计可超过 100%。内存报告采样峰值和最后 20% 与最初 20% 样本的中位数之差。结合时间序列和多轮结果判断内存趋势，单次差值不能证明泄漏。

比较两种架构时使用相同提交、时长和档位。负载程序与中转容器共享运行器资源，测试只覆盖回环网络和模拟业务。即使通过 128 档，也只能说明达到该配置上限下的目标负载。评估真实部署时还需用计划中的服务器、独立客户端和真实链路复测。

### Linux 复测

使用与目标镜像相同架构的 Linux 主机。准备 Docker、.NET SDK、Node.js 和 npm、Python 3、Bash、OpenSSL、curl 和 jq。在仓库根目录执行以下命令。测候选版本时把 `image` 改为对应标签或摘要，使用同一提交的客户端代码。

```bash
set -euo pipefail
image=ghcr.io/nanaminato/relaxdesk-relay:latest
docker pull "$image"
arch=$(docker version --format '{{.Server.Arch}}')
python3 -m unittest discover -s packaging/relay -p 'test_*.py' -v
dotnet build src/RelaxDesk.Tests -c Release -o build/relay-load
bash packaging/relay/test-image.sh "$image" "$arch" build/relay-load/RelaxDesk.Tests.dll
jq '{status, capacity_floor, tiers: [.tiers[] | {sessions, mib_s, control_p95_ms, status}],
     soak: (.soak | {sessions, seconds, mib_s, control_p95_ms, memory_delta_mib, status})}' build/relay-results/capacity.json
```

第三个参数指定负载程序。省略它时只检查 HTTPS 和容器重建。要复测一小时，在执行脚本前设置 `export RELAY_SOAK_MINUTES=60`。脚本只在专用回环容器中临时使用 `Public` 模式，不修改部署中的访问策略。结果保存在 `build/relay-results/`，再次复测前请另存需要比较的文件。

## 传输与会话

分别执行 `RelaxDesk.Smoke.exe --file-window-benchmark`，末尾参数依次使用 `0`、`20`、`100`。对比仅在下行增加延迟时的上传与下载并校验内容。视频回退从停止交付 UDP 数据报计到第一张独立且序号前进的 TCP 帧。呈现、音频与输入恢复分开测量。

### 数据报、丢包和拥塞控制

[视频分片重放](benchmarks/VIDEO-IMPAIRMENT.md)给出确定性乱序、随机和连续丢包、断流的运行命令及统计口径。

分片模型只计算独立丢包下的完整帧概率。实测需同时检查帧交付率、超时、队列丢弃和音频间隔。比较 CUBIC 和 BBR 时使用相同负载，交替运行并读取实际生效配置。

```powershell
dotnet run --project src/RelaxDesk.Tests -c Release -- --datagram-loss-model
dotnet run --project src/RelaxDesk.Tests -c Release -- --datagram-slice-loss
```

```powershell
dotnet run --project src/RelaxDesk.Smoke -c Release -- --quic-datagram-impairment build/mstsc-quic-congestion-native/Release/RelaxDesk.Native.dll
```

```powershell
dotnet run --project src/RelaxDesk.Smoke -c Release -- --quic-datagram-send-queue build/mstsc-quic-congestion-native/Release/RelaxDesk.Native.dll
```

```powershell
dotnet run --project src/RelaxDesk.Smoke -c Release -- --quic-datagram-mixed-media build/mstsc-quic-congestion-native/Release/RelaxDesk.Native.dll
```

```powershell
./scripts/build-native.ps1 -BuildDirectory build/mstsc-quic-congestion-native
dotnet run --project src/RelaxDesk.Smoke -c Release -- --quic-datagram-probe build/mstsc-quic-congestion-native/Release/RelaxDesk.Native.dll
```

### 空闲与时长上限

```powershell
dotnet run --project src/RelaxDesk.Smoke -c Release -- src/RelaxDesk.Host/bin/Release/net11.0-windows/RelaxDesk.Host.dll --session-idle
dotnet run --project src/RelaxDesk.Smoke -c Release -- src/RelaxDesk.Host/bin/Release/net11.0-windows/RelaxDesk.Host.dll --session-maximum
```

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
