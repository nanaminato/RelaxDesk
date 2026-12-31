# 长 GOP、按需 IDR 与 QSV 渐进刷新

2026-12-30，基于 1c10220f。沿用[换路实验](VIDEO-KEY-HANDOFF.md)的 N90 RelaxNetLab、USB 转发、SM-X510 平板和独立 VideoLab 包。源为 1920×1080 匀速滚动小字，60 FPS、20 Mbps 协商上限。保留真实码率自适应、修复分片和 UDP → TCP/TLS → UDP 换路。网关、Host 与平板的时钟独立。

## 正式设置复测（2026-12-31）

本节使用正式 Host 和视频设置协议 7。下文 12 月 30 日的实验 Host、65535 帧 QSV 参数和默认值结论仅针对当时的版本。现有连接端的新配置默认选择 120 秒 GOP、优先 QSV 和网络建议。设置与回退条件见[架构说明](../ARCHITECTURE.md#长-gop-与会话内网络建议)。

Windows 本机 1280×720、60 FPS 合成输入，H.264 与 H.265 的 MFT 对 7200 帧请求均回读 7200。未找到可用的 AV1 MFT 硬编。改用短 GOP，启用 QSV 偏好时也正确回读了 MFT 180 帧。

正式 FFmpeg QSV 后端以 8 Mbps 编解码 H.264、H.265 各 240 帧，均解码 240 帧。每组只有第 0 和 210 帧是独立 IDR，第二张也能让新建的解码器从零开始。H.264 观察到 1 个非独立恢复点。H.265 成功设置刷新参数，去尾零后第 150–179、180–209 帧的总字节分别为 1273 和 5530，未观察到恢复点 SEI，不能仅凭字节变化确认驱动按列刷新。两者均通过 GPU 上传合成画面，未实测物理桌面切屏、HDR 或其他 GPU。

RelaxNetLab 与 SM-X510 各轮测量 22 秒，使用同一 1080p 滚动图和真实硬件解码。G120 请求 120 秒 GOP，关闭 QSV。Q 同样请求 120 秒并启用 QSV。A 为原有的 MFT 180 帧对照。两档弱网的时序同[短时弱网](#短时弱网)。六轮均确认网关清理成功。

| 场景 | 组 | 释放 FPS | 强制 K | 低谷 / 严重 ms | 冻结 ms | 至清晰 ms | 控制 P95 ms |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |
| 100 Mbps | G120 | 48.86 | 2 | 1045 / 416 | 678 | 1963 | 63.48 |
| 100 Mbps | Q | 55.09 | 1 | 1451 / 0 | 421 | 95 | 25.14 |
| 5 Mbps | A | 35.82 | 3 | 1752 / 615 | 2866 | 3697 | 130.03 |
| 5 Mbps | Q | 40.50 | 3 | 719 / 156 | 2809 | 3687 | 157.82 |
| 1 Mbps | A | 33.64 | 3 | 5903 / 737 | 2293 | 2404 | 889.55 |
| 1 Mbps | Q | 36.91 | 6 | 5228 / 725 | 2826 | 2466 | 1034.45 |

100 Mbps 的 Q 组在预热阶段换路，实测目标降至 11.24 Mbps，低谷全部落在重建强制 IDR 段。G120 保持 20 Mbps。两组均未跨越标称 GOP。冻结包含统计窗口边界，至清晰只在有相邻帧的间隔计算。短时弱网四轮均从 UDP 切至 TCP/TLS 后返回 UDP。5 Mbps 下 Q 组严重模糊减少，但两档控制 P95 均升高。1 Mbps 下 Q 组冻结增加 23.2%。单轮不足以归因，**未通过弱网不退化验收**。2 秒注入没有达到持续 12 秒建议阈值。提示、点击、确认和代次切换分别通过模拟网络样本覆盖，未在平板完整前台界面点按。

### 复测正式版

按[实机实验](VIDEO-NETLAB.md#复现)准备网关、原生 DLL、Windows 测试入口和独立 VideoLab APK。开发环境设置 `RELAXDESK_AVCODEC_DIR` 指向已校验的 FFmpeg 9.1 共享 DLL 绝对目录，角色包使用自带的 `ffmpeg-shared`。使用正式 Host，不加 `-EncoderLab`。每个场景选择新输出目录。

```powershell
dotnet src/RelaxDesk.Tests/bin/Release/net11.0-windows/RelaxDesk.Tests.dll --qsv-refresh
$lab = @{ Peer=$peer; Usb=$true; AdbTransport=$transport; AutoPath=$true; Seconds=22 }
./scripts/netlab/video.ps1 @lab -BlurGroup Q -Rate 100 -Loss 0 -Delay 0 -OutputDirectory artifacts/refresh-defaults/Q
./scripts/netlab/video.ps1 @lab -BlurGroup G120 -Rate 100 -Loss 0 -Delay 0 -OutputDirectory artifacts/refresh-defaults/G120
foreach ($group in 'A','Q') {
    ./scripts/netlab/video.ps1 @lab -BlurGroup $group -Event weak -Rate 5 -Loss 5 -Delay 60 -ExtraUdpDelay30 -OutputDirectory "artifacts/refresh-defaults/weak-$group"
    ./scripts/netlab/video.ps1 @lab -BlurGroup $group -Event weak -Rate 1 -Loss 1 -Delay 40 -OutputDirectory "artifacts/refresh-defaults/weak1-$group"
}
python scripts/netlab/blur.py (Get-ChildItem artifacts/refresh-defaults/*/*.log).FullName
```

## 如何判读

- 预热 15 秒后记录 Android 解码释放与 PixelCopy 样本。固定与移动文字区 MAE 均达到 1.5 时记作低谷，均达到 5 时计入严重模糊。按相邻采样间隔估算时长。冻结为每个释放间隔超过 250 ms 的部分之和，包含窗口两端。零表示样本中未观测到。阈值只用于这张合成图。
- 记录 MFT 的实际 GOP 回读和独立输出。65535 帧请求两次回读均为 180，实验无效。3600 帧在 60 FPS 配置下相当于 60 秒，实际间隔随有效帧率变化。没有把长 GOP 记作无限 GOP。
- FFmpeg 9.1 的 `h264_qsv` 组共用原 BGRA → NV12 着色器，再经 D3D11 staging 回读到系统内存。请求 65535 帧、无 B 帧、异步深度 1、禁用前瞻、强制 I 帧使用 IDR。vertical 组单独开启竖向刷新，每 180 帧发起一次、每次覆盖 30 帧。用码流中 recovery point SEI 的 `recovery_frame_cnt=29` 核对。恢复点不能替代 Android 启动所需的 SPS、PPS 与 IDR。QSV 未提供 MFT 属性回读，调码率沿用现有的重建路径。编码耗时包含回读和上传成本。
- 仅在专用原生构建中启用实验。测试用自动路径，连接至合成 Host，未操作真实用户桌面。未覆盖完整应用输入、屏幕缩放、Windows Viewer 或其他 GPU 驱动。控制 P95 是 ping 往返时间，不能代替输入到显示延迟。

## 稳定链路

网关 100 Mbps，无额外延迟或主动丢包。各轮独立运行，未锁定底层隧道和 USB 队列。除标明外均测量 60 秒。

| 轮次 | 编码器与配置 | 释放 FPS | 自然 / 强制 K | 低谷 / 严重 ms | 冻结 ms | 编码 P95 ms | 含修复 Mbps |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |
| a1 | MFT 180 | 48.70 | 16 / 1 | 2666 / 238 | 0 | 4.02 | 16.75 |
| c10 | MFT 600 | 40.72 | 4 / 0 | 242 / 0 | 213 | 4.08 | 13.89 |
| long30 | MFT 1800 | 47.92 | 1 / 4 | 2322 / 307 | 2492 | 4.10 | 10.69 |
| long60 | MFT 3600，测量 75 秒 | 46.21 | 1 / 0 | 235 / 0 | 97 | 4.14 | 15.73 |
| mft120 | MFT 7200，T 未触发 | 58.85 | 0 / 0 | 0 / 0 | 0 | 3.84 | 20.02 |
| intra2 | QSV vertical | 53.97 | 0 / 0 | 0 / 0 | 0 | 5.46 | 18.36 |
| qlong2 | QSV long | 58.67 | 0 / 0 | 0 / 0 | 0 | 5.54 | 19.96 |

默认组采到的 16 个自然关键帧全部命中低谷。long30 发生自动换路，1635 ms 低谷落在强制刷新段。intra2 记录到 18 个刷新点，qlong2 为零。两组实际编码目标同为 20 Mbps，两区 MAE P95 分别为 0.64 / 0.72 和 0.28 / 0.33。该对照中长 GOP 已足以消除采样到的周期性低谷，尚未见渐进刷新进一步改善。两组的编码耗时相对 a1 都增加超过 5%，实际 FPS 不同，不能将线上流量差异单独归因于编码器。

首轮 intra1 的 TCP 重建沿用了可靠路径 GOP 设置，实验后端切回 MFT。该轮 14 张强制 K、9973 ms 低谷、5004 ms 冻结，不能用于单后端对照。已修正实验选择，并检查每次重建后的实际后端。22 秒预检 qs-base 和 qs-intra 都未观测到低谷，但前者已降至 11.24 Mbps。

## 按需刷新

在网关开始下发 UDP 后约第 22、30 秒，各丢弃 8 个满尺寸下行包。测量 25 秒。按序号关联 Host 实际输出的 Annex B 帧、路径与平板释放。初测 idr60 收到 5 张恢复 IDR，前两张大关键帧分别写入 494、409 ms。在后一个恢复点，连续三张 IDR 的编码大小从 568485 B 降到 154095 B，再降到 58902 B，最后一张释放后 854 ms 才采到清晰文字。

T 组只在平板已经等待独立解码帧时，暂缓对正在接收的大 AVC 关键帧的定时重试。需已解析正确的分片头、整帧至少 64 KiB、100 ms 内有新片、从第一片起不足 600 ms。重复片不续期。初次请求、尾帧检测、解码错误、重试次数上限、换路和断流超时保持原有处理。

| 轮次 | 编码器 | 请求 / 强制 K | 暂缓次数 | 低谷 / 严重 ms | 冻结 ms |
| --- | --- | ---: | ---: | ---: | ---: |
| timer60 | MFT 3600，T | 2 / 3 | 1 | 763 / 0 | 333 |
| timer-ctrl | MFT 3600，A | 4 / 4 | 0 | 1435 / 564 | 212 |
| timer60b | MFT 3600，T | 2 / 2 | 2 | 0 / 0 | 122 |

timer60 第三张 IDR 对应从 20 降至 11.24 Mbps 的重建。后两轮全程 20 Mbps。仅看这组的重复请求有改善，第一轮冻结高于对照。intra-loss2 的 QSV 渐进刷新组实际降到 11.24 Mbps，仍释放 3 个强制 IDR，严重模糊 501 ms。

## 连续损坏恢复帧

在平板接收侧第 21 秒起丢弃一张 P 帧的首片，再对接下来的两张恢复关键帧各丢掉同一 XOR 组的第 6、7 号数据片。保留关键帧首片与校验片。分析器要求三张受损帧均未释放，恢复后的第一帧具有 SPS、PPS 和 IDR。L 为对照，LT 额外启用 T 的暂缓策略。

首版只检查时间和新片。dropA 和 dropT 的释放间隔分别为 532、741 ms。随后增加条件，要求从首片起至少连续收到 64 片，且最高片号与首个缺片的距离小于 64。以下四轮均为 MFT 7200，前两轮使用相同的网关突发丢包，后两轮只在平板丢片。

| 轮次 | 场景 | 强制 K | 暂缓次数 | 低谷 / 严重 ms | 冻结 ms | 至清晰 ms |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| sbaseline | 突发 A | 3 | 0 | 598 / 167 | 207 | 1045 |
| sburst | 突发 T | 2 | 1 | 210 / 0 | 99 | 475 |
| sctrl | 连续损坏 L | 3 | 0 | 1029 / 516 | 293 | 1595 |
| sdrop | 连续损坏 LT | 3 | 0 | 772 / 395 | 485 | 1517 |

sctrl 损坏 973、976、979，恢复于 989，释放间隔 543 ms。sdrop 损坏 1239、1242、1243，恢复于 1246，释放间隔 735 ms。两轮均由第三张恢复 IDR 重新开始解码。两次都没有触发暂缓，不能将差异归因于该策略。突发组的一次改善也不足以支持默认启用。

## 短时弱网

从网关首个下行 UDP 包算起，第 22 秒切入弱网，持续 2 秒，测量窗口为 22 秒。1 Mbps 档每向增加 40 ms、丢包 1%。5 Mbps 档每向增加 60 ms、丢包 5%，UDP 每向另加 30 ms。至清晰从 Android 最长释放间隔前最后一帧算起，直到恢复后首次采到新释放画面且两区 MAE 较小值低于 1.5。该值包含停顿时间，单轮读数不能估计恢复 P95。

| 轮次 | Mbps | 编码配置 | 释放 FPS | 低谷 / 严重 ms | 冻结 ms | 至清晰 ms | 控制 P95 ms |
| --- | ---: | --- | ---: | ---: | ---: | ---: | ---: |
| w1a | 1 | MFT 180 | 39.82 | 3086 / 671 | 2645 | 2492 | 1153 |
| w1i2 | 1 | QSV vertical | 40.86 | 367 / 97 | 2871 | 3525 | 848 |
| w5a | 5 | MFT 180 | 47.50 | 1469 / 422 | 2089 | 2618 | 131 |
| w5i | 5 | QSV vertical | 50.86 | 1814 / 406 | 1796 | 2899 | 131 |
| s1a | 1 | MFT 180 | 38.50 | 3788 / 234 | 2939 | 3382 | 948 |
| s1t | 1 | MFT 7200，T | 42.23 | 1017 / 490 | 2663 | 3937 | 1061 |
| s5a | 5 | MFT 180 | 44.00 | 4290 / 1882 | 2768 | 2407 | 129 |
| s5t | 5 | MFT 7200，T | 49.41 | 1079 / 483 | 2327 | 3682 | 130 |

w 组均从 UDP 切到 TCP/TLS 再回到 UDP。s 组的两轮对照也经历换路，两轮 T 始终使用 UDP，暂缓次数均为零。各轮注入前帧率与自适应降码率幅度不同。实验期间曾因测试脚本复用本机转发变量导致 UDP 重试失败，已分离 Host 路径与套接字，失败轮次未纳入表格。

**弱网恢复尚未通过验收。** 两个候选方案在两档下的单次至清晰时间均比各自对照长 10% 以上。稳定链路的 mft120 两区 MAE P95 为 0.30 / 0.34，但 60 秒测量短于标称 120 秒 GOP，不能推断跨 GOP 边界也没有低谷。尚需重复配对、覆盖冷启动、输入到显示延迟及完整应用。保留生产默认编码和重试策略。

## 复现

按[实机视频实验](VIDEO-NETLAB.md#复现)准备网关、Windows 测试入口和同版本独立 VideoLab APK。确认 USB 平板的 `$transport` 与本机网关对端地址 `$peer`。专用 Host 含 FFmpeg 动态库，仅用于本地合成实验，不进入标准安装包。

```powershell
./scripts/netlab/build-encoder-lab.ps1
$lab = @{ Peer=$peer; Usb=$true; AdbTransport=$transport; EncoderLab=$true; AutoPath=$true }
$out = 'artifacts/gop-qsv/recheck'
./scripts/netlab/video.ps1 @lab -BlurGroup A -Seconds 60 -Rate 100 -Delay 0 -Loss 0 -LabQsv vertical -OutputDirectory $out
python scripts/netlab/blur.py (Get-ChildItem "$out/*.log").FullName
```

每轮使用独立输出目录。去掉 `-LabQsv vertical` 得到默认组，替换为 `-LabQsv long` 关闭渐进刷新，或替换为 `-LabGopFrames 7200` 运行 MFT 长 GOP。保持相同的编码参数，分别选择下列场景。

- 突发丢包使用 `-Event refresh -Seconds 25 -Rate 100 -Delay 0 -Loss 0`，分别测 A 和 T。
- 连续损坏使用 `-Seconds 22 -Rate 100 -Delay 0 -Loss 0`，分别测 L 和 LT。
- 短时弱网使用 `-Event weak -Seconds 22`，配合 `-Rate 1 -Delay 40 -Loss 1` 或 `-Rate 5 -Delay 60 -Loss 5 -ExtraUdpDelay30`。
