# 目标设备测试清单

请在空闲测试设备上按本页复测。准备本机操作者，使用测试文件和空白编辑器，出现卡键或失控时可从 Host 停止共享。

## 环境记录

记录两端版本/提交、包来源、OS、CPU/GPU/驱动、显示器/分辨率/刷新率、DPI/HDR、网络拓扑、传输模式及视频目标。Android 另记机型、系统、解码器和构建配置。

## 基本用例

| 项目 | 检查内容 |
| --- | --- |
| 首次连接 | 核对证书、拒绝错误密码、本机批准、拒绝或取消不会取得控制 |
| 再次连接 | 正确密码与设备信任生效，撤销后不能继续使用原授权 |
| 画面 | 静止、滚动、拖动和视频；缩放、多屏、DPI/HDR 单独记录 |
| 输入 | 键盘、输入法、鼠标与滚轮；[动态光标样式](CURSOR-SYNC-VALIDATION.md)、热点精度、混合 DPI 缩放、无黑框/双鼠标；断开后无卡键或旧输入重放 |
| 资源 | 启用所需剪贴板与声音，测试双向文件复制、完整性和静音 |
| 中断与接管 | 网络中断、明确接管、停止共享及重连，确认旧端不抢回 |
| 部署 | 当前用户安装/升级/卸载；可选服务的真实 UAC、SCM、登录/重启单独测试 |
| Android 生命周期 | 旋转、前后台、Surface 重建、断线后重连及长时温度 |

锁屏、UAC、管理员窗口、显卡设备丢失与跨账户服务是独立场景；普通桌面成功不能代替它们。

每项记录通过、失败或未测，附版本和复现步骤。性能采样按[比较方法](../BENCHMARKS.md)和[弱网指南](../benchmarks/WEAK-NETWORK-TESTING.md)执行；没有外部仪器时将物理 input-to-photon 标为未测。

## MSTSC 对齐双机复测

使用同次构建的 Windows x64 Host 和 Viewer 角色 ZIP。将 ZIP 和对应 `.sha256` 文件复制到测试机，解包前用 `Get-FileHash -Algorithm SHA256 -LiteralPath <ZIP>` 校验。Host 从本地窗口启动共享并批准首次连接，Viewer 从设备库连接。每轮保存解包版本、传输模式、实际编码和解码路径及帧尺寸。当前构建版本及产物位置见 [MSTSC 对齐验收](../benchmarks/MSTSC-COMPARISON.md#9-实施顺序与验收)。

本机用 `scripts/verify-role-packages.ps1` 验证解包产物时，将角色包中的 `RelaxDesk.Native.dll` 放在 `-SmokeApplication` 的程序目录，供 H.264 解码和 QUIC 测试使用。启用 `-VerifyAdaptiveIce` 时还需提供用 `-p:RelaxDeskIceTests=true` 构建的 `-TestsApplication`，并将同一份 DLL 放在 Tests 程序目录。验收在运行媒体和连接用例前核对 Tests 目录中的 DLL SHA-256。

| 验收项 | 操作和证据 |
| --- | --- |
| 4:4:4 清晰度和耗时 | 在测试文档滚动场景按 [弱网指南](../benchmarks/WEAK-NETWORK-TESTING.md) 复测 4:2:0 与 4:4:4。用 [远程位图采样](../benchmarks/BENCHMARK-COLLECTION.md#remote-bitmap-collection) 或 Viewer 诊断 ZIP 记录解码样本数、P50/P95、提交速率和实际尺寸。用 ZIP 中的 `presentedVideo` 核对采样时的实际媒体路径，另记链路速率 |
| RGB 像素无损 | 用同一篇文档分别在不限速和 60 Mbit/s 视频下行滚动。用远程位图采样 `rgb-full` 和 `rgb` 记录实际尺寸、编解码 P50/P95、位图提交速率、视频流量及三种 RGB 帧数。另在正常会话选择 100% 缩放核对文字，手动刷新后确认继续呈现。[远程位图采样](../benchmarks/BENCHMARK-COLLECTION.md#remote-bitmap-collection) · [同机对照](../guides/RGB-LOSSLESS-SETTINGS.md#windows-rgb-差分实屏回环) |
| 混合 DPI 双屏 | 横屏和竖屏使用不同 DPI，依次测试「所有显示器」和两个独立窗口。核对两屏的边角、拖动、释放与重连后的目标屏，记录各窗口提交时延及整帧读回 |
| 窗口跟随 | 启用「随窗口调整分辨率」，放大、缩小及最小化恢复。记录实际出画尺寸、可用输入恢复时刻及限制来源。另用 Host 的 720p 上限确认放大窗口后仍受限 |
| 同尺寸画质切换 | 固定分辨率，关闭自动画质，在 GPU 模式往返切换两个目标码率。记录新画面代次和可用输入恢复时刻。导出的 Viewer 诊断记录 `decode_h264_generation_reuse` 与 `gpu_generation_first_submit`，另记录整帧读回和 GPU 渲染器创建次数 |
| Windows 组合键归属 | 主会话分别选择本机、远端和仅全屏时远端，验证窗口及全屏情况下的归属。逐屏窗口确认 Win 组合键留在本机，按住 Ctrl 或 Shift 后激活逐屏窗口再点击或滚动，检查 Host 收到修饰键。分别在组合键按住期间失焦、退出全屏和断开，确认两端均无卡键 |
| 软件编码负载 | 固定输入任务和 Host 分辨率，分别运行远程位图探针的 `h264-hardware` 和 `h264-software`。核对实际编码路径并记录 CPU/GPU、提交 FPS 和帧间隔。正常会话中软编限帧时检查提示，允许自动降分辨率时另记新尺寸和降档耗时。[远程位图采样](../benchmarks/BENCHMARK-COLLECTION.md#remote-bitmap-collection) |
| 物理连接寿命 | 在 Host 本地设置短时长或空闲超时，分别验证持续输入、仅心跳与停止输入的行为。确认到期时控制关闭，且没有卡键和旧输入重放 |
| MSTSC 响应对照 | 在支持 RDP Host 的测试机上按同一网络与固定任务做 A/B。[输入到发光采样](#mstsc-输入到发光采样)提供共同靶面和相机逐帧记录方式。Windows Home 上验证 RelaxDesk 物理桌面 |

做可重复的滚动对照时，在 Host 主屏运行 `--office-motion-target`，Viewer 的远程位图采样加 `--office-motion`。短测预热 5 个不同标记并测量 60 个不同标记。测持续帧率与尾延迟时加 `--steady-state`，预热至少 3 秒后测 30 秒，记录 `bitmap_probe_window`、提交 FPS 和各阶段的 P50/P95。实际显示耗时仍用外部采样。[双机滚动步骤](../benchmarks/BENCHMARK-COLLECTION.md#repeatable-office-motion-across-two-windows-pcs)

Viewer 侧可用 `scripts/benchmark-office-motion.ps1` 顺序完成整组稳态对照。以两台机器仍使用相同靶面和链路为前提，分别收集 30 和 60 FPS，保留输出目录中的摘要和原始日志。Host 仍按现有会话审批规则处理每轮连接。[整组采集命令](../benchmarks/BENCHMARK-COLLECTION.md#repeatable-office-motion-across-two-windows-pcs)

比较软硬编资源占用时，先同步两机时钟。Viewer 用矩阵脚本的 `-MeasureViewerResources` 保存资源日志，Host 在本机用 `measure-resources.ps1` 采样。按每轮摘要的 `sample_start_utc` 和 `sample_end_utc` 选取完整落在窗口内的 CPU 区间，并保留 GPU 引擎计数。[资源采样方法](../benchmarks/BENCHMARK-COLLECTION.md#repeatable-office-motion-across-two-windows-pcs)

超限双屏使用独立媒体流时，连接前将 Viewer 的日志设为「详细文件日志」。完成测试后关闭两个独立窗口，在 `%LOCALAPPDATA%\RelaxDesk\logs\viewer.log` 中按同一 `correlation_id` 收集 `display_media_receive` 行。按显示器和视频代次记录 `frames`、`decoded_frames`、`decode_p95_ms`、`bitmap_submit_p95_ms` 或 `gpu_present_p95_ms`。按绑定记录 `decode_readback_bytes`，除以 `decoded_frames` 可得到每个成功解码帧的 GPU 读回字节数。GPU 行还提供 `render_readback_bytes` 和包含重绘的 `gpu_presents`。位图行的 `bitmap_decoder` 给出实际解码路径。同一轮打开的两个窗口可用各自的 `first_submit_session_ms` 求首次提交时间差。用外部测量记录实际屏幕显示时间差。

当前包的本机回环记录见 [MSTSC 对齐验收](../benchmarks/MSTSC-COMPARISON.md#9-实施顺序与验收)。解包后的服务载荷返回正确版本。上一版的 143 项隔离文件、ACL 和模拟 SCM 事务检查已通过。机器级 `--what-if` 会读取已安装服务的受保护状态与注册信息，当前普通账户尝试时返回 `UnauthorizedAccessException`。系统服务操作与上表的双机用例仍待现场验证。

### 双机 SSH 转发媒体采样

2026-12-07 使用 Windows Server 2022 Standard 的普通控制台会话采集单个 2560×1440 SDR 输出，Windows 11 Home Viewer 在另一台机器接收。两端使用 `594345d6` 的角色载荷，Host 单独叠加 `7038160` 构建的程序集以隔离验证夹具的审批存储。`--physical-motion-host-fixture` 只监听服务器回环，Viewer 通过 SSH 转发连接并验证 TLS 证书指纹。每轮分别使用密码和设备证明并由夹具批准一次。两端结束后原生资源归零，服务器的现用 TOTP 策略通过了字节摘要前后核对。

在服务器控制台启动 `--office-motion-target --fps 30`，Viewer 用 `--remote-bitmap-probe` 和 `--office-motion --fps 30` 验证解码标记和 WPF 提交像素。短测按 4:2:0、4:4:4、4:4:4、4:2:0 交替，每轮测量 60 个不同标记。4:2:0 采用软编硬解，提交为 29.53–31.10 FPS，解码 P95 为 6.49–6.54 ms。4:4:4 使用 FFmpeg，提交为 14.45–14.48 FPS，解码 P95 为 13.82–15.15 ms。

| 稳态模式 | 测量窗口 | 提交帧数 | WPF 提交 FPS | Host 编码 P95 | Viewer 解码 P50 / P95 | 完整帧接收至提交 P95 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| H.264 4:2:0 软编硬解 | 30.032 s | 886 | 29.50 | 20.26 ms | 5.92 / 6.97 ms | 7.90 ms |
| H.264 4:4:4 | 30.051 s | 436 | 14.51 | 26.93 ms | 13.05 / 14.34 ms | 15.20 ms |

此轮测到的提交帧率包含 SSH 转发路径的影响。原始日志位于 `build/mstsc-two-pc`。

### 双机局域网直连媒体采样

同日用同一对设备、同一 2560×1440 SDR 滚动场景和 30 FPS 请求，按 4:2:0、4:4:4、4:4:4、4:2:0 顺序各跑两轮。Host 夹具以 `--physical-motion-host-fixture --lan <Host地址> <端口> <Viewer地址>` 绑定指定私网地址和端口，只接收指定 Viewer。Viewer 直接连接该地址并验证 TLS 证书。SSH 用于启动夹具和收集日志。四轮均存有 Viewer 进程的直连 TCP 套接字及 Host 所见的 Viewer 对端地址，并各通过一次密码和设备证明后的审批。

| 模式 | 采样窗口 | WPF 提交帧数 | 提交 FPS | Viewer 解码 P50 / P95 | 应用层视频码率 |
| --- | ---: | ---: | ---: | ---: | ---: |
| H.264 4:2:0 软编硬解 | 30.007–30.033 s | 885–886 | 29.49–29.50 | 5.68–5.69 / 6.37–6.43 ms | 7.96 Mbit/s |
| H.264 4:4:4 FFmpeg | 30.007–30.054 s | 421–422 | 14.01–14.06 | 12.31–12.42 / 13.22–13.35 ms | 91.09–91.28 Mbit/s |

Host 网卡协商 1 Gbit/s，Viewer 网卡协商 100 Mbit/s。4:4:4 的应用层视频码率已接近 Viewer 的链路速率，直连的提交帧率与前一轮 SSH 转发采样接近。应用层码率按提交帧字节除以实际测量窗口计算。状态核对、套接字证据和进程日志位于 `build/mstsc-two-pc-lan`。混合 DPI 双屏和 MSTSC 输入到发光仍待验收。

#### 4:4:4 短 GOP 与关键帧限峰

本实验仅在局域网夹具上双端启用。Host 以 `--physical-motion-host-fixture --lan <Host地址> <端口> <Viewer地址> --short-gop` 启动，经密码、设备证明及本地审批后，向显式请求此实验的 TCP/TLS Viewer 协商短 GOP。对照组使用 `h264-444`，实验组使用 `h264-444-gop`。两组 Viewer 均使用 `--remote-bitmap-probe <Host地址> <端口> <用户> <模式> --office-motion --steady-state --fps 30`。靶面使用 `--office-motion-target --fps 30`。以下初始结果对应 `76f70a1c`。

实验组使用 libx264rgb、CRF 11、15 个编码帧为一组、无 B 帧，禁用场景切换插入 IDR。x264 以 30 FPS 时基使用 85 Mbit/s 的 VBV 最大码率和 8 Mbit 缓冲约束编码峰值。测量还记录实际提交的最大 IDR 编码体积。正常周期内复用 FFmpeg 编码进程，Host 收到刷新请求时通过重启编码进程生成 IDR。Viewer 在参考链中断后等待 IDR，恢复时重建解码状态，避免呈现缺少参考的帧。

2026-12-07 在同一对双机上测量 2560×1440 SDR 和 30 FPS 请求。两端协商 6 个 FFmpeg 线程。沿用百兆 Viewer 网口、真实 DXGI 办公滚动及直接 TCP/TLS 路径，SSH 负责夹具控制和日志回收。4:4:4 逐帧 IDR 有三轮有效稳态样本，短 GOP 有两轮。每轮预热约 3 秒，测量 30.017–30.041 秒。另有两轮短 GOP 采样因 Host 显示拓扑暂时不可用而提前退出。两轮成功的短 GOP 分别有 23 和 22 次 P 帧的画面标记未通过双行校验，探针将它们排除在下表的有效提交中。

| 指标 | 逐帧 IDR | 短 GOP 加 VBV |
| --- | ---: | ---: |
| 有效 WPF 提交帧数 | 420–421 | 810 |
| 有效 WPF 提交 FPS | 13.98–14.01 | 26.97–26.98 |
| 提交帧应用层视频码率 | 90.76–91.11 Mbit/s | 47.05–47.30 Mbit/s |
| Viewer 解码 P50 / P95 | 12.41–12.74 / 13.30–13.65 ms | 10.08–10.29 / 12.39–12.79 ms |
| 相邻有效提交间隔 P50 / P95 | 71.08–71.29 / 74.64–74.86 ms | 31.73–31.95 / 106.36–107.07 ms |
| 到 IDR 的提交间隔 P95 / 最大值 | 74.64–74.86 / 77.36–79.48 ms | 117.41–118.75 / 118.97–122.05 ms |
| IDR 后首个 P 帧的提交间隔 P95 | — | 16.61–18.28 ms |
| 各轮最大已提交 IDR 体积 | 876,597–878,267 字节 | 934,358–944,371 字节 |

到 IDR 的提交间隔从前一个有效位图提交量至 IDR 位图提交。短 GOP 的 56 个 IDR 约每半秒出现一次。VBV 下仍有约 0.94 MB 的 IDR，平均码率下降的同时，IDR 附近的出画间隔增大。短 GOP 保留为实验入口。

恢复探针分别使用 `h264-444-recovery` 和 `h264-444-gop-recovery`，省略 `--steady-state`。探针在 TCP/TLS 完整收帧后、解码前丢掉一个访问单元。对照组丢第 15 个 IDR，实验组丢第二个 IDR 后的首个 P 帧。计时从被丢帧完整到达 Viewer 开始，到首个有效 WPF 位图提交结束，同时记录使解码恢复的 IDR 序号与刷新请求数。

所有六轮恢复实验均保持 2560×1440、30 FPS 请求和百兆直连。逐帧 IDR 三次均由序号 16 直接恢复，丢帧到提交耗时 79.82、81.43、82.21 ms。短 GOP 三次均丢序号 17，Viewer 各请求一次 IDR、跳过两个依赖帧，在序号 20 恢复提交，耗时 299.23、303.06、326.09 ms。

有效轮次均核对 Viewer 进程的直连套接字、Host 本地审批和两端原生资源归零。测试前后的 Host 现用 TOTP 策略摘要一致。原始记录及各轮统计位于 `build/mstsc-short-gop/gop-{matched,repeat}-*`、`matched-measurements.json` 与 `repeat-measurements.json`。`RelaxDesk.Smoke --h264-444-short-gop` 验证周期 IDR、预测帧颜色、断链请求和强制 IDR 恢复，`--h264-444-resize` 覆盖原逐帧 IDR 路径的 720p 至 4K 尺寸切换。

#### 短 GOP 的 IDR 与恢复复测

复测保留 15 帧 GOP、CAVLC、CRF 11 和 85 Mbit/s VBV 最大码率，改用 x264 `veryfast` 并将 VBV 缓冲从 8 Mbit 降到 6 Mbit。Host 在后台预热一个同尺寸 FFmpeg 编码进程，收到刷新请求时，从该进程的首个真实画面输出独立 IDR。如果备用进程尚未就绪，按需启动编码进程。Viewer 在同一视频流内检测到缺帧时跳过受影响的依赖帧，收到 IDR 后继续使用现有解码进程。来源或视频代次变化仍重建解码状态。

同一 90 帧 1440p 办公滚动参考素材的离线筛选中，最大编码帧为 956,805 字节和 716,244 字节，RGB PSNR 为 42.77 和 40.61 dB，可见编码体积与画质的取舍。命令与结果位于 `build/mstsc-short-gop-tuning/compare-coding.ps1` 和 `build/mstsc-short-gop-tuning/coding-comparison.json`。

2026-12-07 使用同一对机器、同一 2560×1440 SDR 办公滚动靶面、30 FPS 请求、六线程及百兆 TCP/TLS 直连。按旧、新、新、旧顺序采样，每轮预热约 3 秒，采样 30.005–30.030 秒。两组均使用 `h264-444-gop`，旧组使用 `76f70a1c` 对应的实现。旧组每轮有 23 个 P 帧未通过画面标记校验，新组分别为 0 和 1，均从有效提交数排除。

| 指标 | 优化前 | 优化后 |
| --- | ---: | ---: |
| 有效 WPF 提交帧数 | 810–814 | 856–858 |
| 有效 WPF 提交 FPS | 26.97–27.12 | 28.53–28.57 |
| 提交帧应用层视频码率 | 46.1–46.5 Mbit/s | 37.8–38.1 Mbit/s |
| Host 编码 P95 | 26.43–26.84 ms | 29.64–29.94 ms |
| Viewer 解码 P95 | 12.33–12.35 ms | 11.80–11.93 ms |
| 相邻有效提交间隔 P95 | 105.14–107.12 ms | 85.60–86.44 ms |
| 到 IDR 的提交间隔 P95 | 118.37–119.54 ms | 98.94–99.44 ms |
| 到 IDR 的最大提交间隔 | 119.99–120.45 ms | 100.58–101.41 ms |
| 各轮最大已提交 IDR | 931,032–932,006 字节 | 702,527–716,085 字节 |

另按上一节的方法，在相同直连和画面设置下，各注入三次参考帧丢失。探针均在第 17 帧收齐后丢弃该 P 帧，发送一次刷新请求，跳过 2–3 个依赖帧，从序号 20 或 21 的 IDR 恢复。优化前的恢复时间为 293.00、303.70、376.13 ms，优化后为 155.88、181.38、206.60 ms，中位数缩短约 40%。优化后三次均使用预热的编码进程，丢帧至 IDR 收齐为 143.36–193.18 ms，恢复 IDR 的解码为 11.70–12.67 ms。

十轮均核对 Viewer 进程的直连套接字、Host 本地审批和两端原生资源清理。Host 的夹具 FFmpeg 进程在断开后全部退出，现用 TOTP 策略摘要一致。日志与原始测量位于 `build/mstsc-short-gop-tuning/goptune-ab-*` 和 `build/mstsc-short-gop-tuning/ab-measurements.json`。

### 本机实屏会话期限

在已解锁的普通 Windows 桌面，用同次 Release 构建的 Smoke 和 Host 分别运行两种策略。夹具仅监听本机回环，使用临时密码、固定证书指纹、设备证明和单次审批。每次仅启用一种 1 分钟期限，使用生产采集与 TCP/TLS 路径，定期发送心跳和关键帧请求。

```powershell
RelaxDesk.Smoke.exe <Host.exe> --physical-session-limit idle
RelaxDesk.Smoke.exe <Host.exe> --physical-session-limit maximum
```

2026-12-07 在同一台 2560×1440 Windows 机器上，各运行一次。从本地批准到 Smoke 收到明确的结束消息，两轮均为 60.00 秒。空闲超时轮收到 106 帧，到期前最后一帧距结束 2.56 秒。时长上限轮收到 31 帧，到期前最后一帧距结束 2.57 秒。两轮各收到 59 次心跳回复，均确认结束原因不可重试，Host 均记录原生资源归零并尝试释放输入状态。原始日志位于 `build/mstsc-session-limit-reasons/physical-{idle,maximum}.txt`。

Smoke 的 `--session-idle` 和 `--session-maximum` 合成用例使用测试输入回调，分别验证获接受的输入重置空闲计时、连续输入无法延长时长上限。Windows Viewer 的 `--quic-recovery-lifecycle input-idle` 和 `--quic-recovery-lifecycle maximum-duration` 验证对应状态文案和停止重连。实屏用例未注入输入。实际键鼠释放和双机 Viewer 到期提示仍需按上表复测。

验证角色 ZIP 时，在已解锁的桌面向 `scripts/verify-role-packages.ps1` 传入 `-VerifySessionLimits`。这会在解包后的 Host 上运行两个实屏时限用例，并在解包后的 Viewer 上合成对应的结束事件。逐项日志为 `packaged-physical-session-*.stdout.txt` 和 `packaged-viewer-session-*.stdout.txt`，总结果写入 `result.json` 的 `session_limits` 字段。

### MSTSC 输入到发光采样

在已配置 RDP Host 的 Windows Pro 或 Server 上，分别通过 RelaxDesk 和 MSTSC 连接同一台 Host，在各自的目标桌面运行同一个靶面程序。保持 Viewer 机器、链路、显示器刷新率、缩放和靶面在屏幕上的位置一致，记录两种会话的实际分辨率及已知编码路径。使用含本靶面入口的 Release Viewer 运行 `RelaxDesk.Viewer.exe --input-latency-target`。源码构建可用 `dotnet run --project src/RelaxDesk.Viewer -c Release -- --input-latency-target`。

初始靶面为黑色。F8 或靶面内鼠标左键按下会把它切为白色并增加响应计数。F7 重置为黑色，等 Viewer 上再次看到黑色后再触发下一次。键盘和鼠标各用独立的记录文件，两种连接采用相同输入设备及同样的尝试数，每种至少尝试 30 次并记录超时。可交替运行两种连接，再按各自的顺序为试次编号。

用同一台高速相机在同一画面记录输入开关的同步触发光与 Viewer 屏幕上固定区域。`trigger_frame` 是触发光首次出现的原始帧，`response_frame` 是该区域首次出现白色响应的原始帧。固定相机、曝光和所选区域，保留源素材。使用实际恒定采集帧率，勿用慢动作播放帧率或插帧后的素材。超过统一等待时限仍无可辨识响应时，保留试次并将 `response_frame` 留空。[高速相机与触发光测量方法](https://sid.onlinelibrary.wiley.com/doi/full/10.1002/jsid.1104)

CSV 列为 `mode,trial,trigger_frame,response_frame`。`mode` 填 `relaxdesk` 或 `mstsc`，各模式的 `trial` 按触发尝试从 1 开始连续编号，包含靶面未响应的试次。以下命令以实际恒定采集速率为 240 FPS、等待时限为 1000 ms 的录像为例。

```powershell
python scripts/summarize-input-latency.py path/to/annotations.csv --fps 240 --timeout-ms 1000
```

汇总使用两帧编号之差和采集帧间隔，分别报告响应 P50、最近秩 P95、成功样本数及超时数。P50/P95 只用于已看到响应的试次，结果应连同超时数和相机采样间隔解读。靶面测量的是单次输入反馈，连续滚动、文字清晰度和办公工作负载仍按各自的基准记录。

## 自适应选路证据

本地原生回归于 2026-12-04 使用 `e4d2eb4` x64 Host ZIP 解出的程序和 `juice.dll` 执行 `--relay-host-ice`。IPv6 ICE 数据报、迟到 STUN 候选刷新、备用 STUN 轮换、QUIC 控制与文件并发、UDP 丢失时的同会话回退、以及中断上传的 SHA-256 续传校验均通过。日志为 `build/adaptive-native-ice-role-verification/full-ice-regression.txt`。STUN 与网络故障由本地夹具模拟。

同日用 `d0f6787` x64 角色包的 Host 与 `juice.dll` 执行 `--relay-background-ice-network-change`。注入网络变化后，第二轮 ICE 使用新票据并成功提名，TCP 在等待重试时继续接收画面。切断新 UDP 路径后在原批准会话内回到 Relay。该次本机样本从审批到首帧 518.5 ms，从首帧到升级 15.58 s，切断 UDP 到回退 1.09 s。升级后的观测窗口内 Relay 视频流量为 0 字节。日志为 `build/adaptive-packaged-network-change/result.log`。物理网卡切换仍需双机验证。

用同一角色包在本机分别运行 `--relay-background-ice-idle <Host.exe> initial` 和 `reconnect`。首次连接和 TCP 重连在后台 ICE 升级后均继续传输 UDP 视频 35 秒，超过配置的 30 秒 Relay 空闲时限。切断 UDP 后在原批准会话内恢复 Relay 视频，两个样本分别耗时 1,059.9 ms 和 1,061.3 ms。日志为 `build/adaptive-packaged-standby/initial.log` 和 `reconnect.log`。

在 Windows Viewer 打开诊断日志后，按 [自适应连接架构的场景矩阵](../design/ADAPTIVE-CONNECTIVITY.md#9-实施顺序与验收) 逐项测试。使用日志中同一 `correlation_id` 的 `first-frame` 和 `adaptive_path` 行核对首帧与视频、控制路径的变化。`attempt_ms` 从本次连接尝试开始计时，包含首次审批等待。`after_connect_ms` 从会话协商完成计时。控制或视频切换时，`adaptive_path` 使用同一时钟，记录 Viewer 首次观察到该路径的时间。另记外部断网或恢复的操作时刻、实际网络类型和测试结果。每个场景单独汇总，同一本机回环结果留在自动化报告中。

在 Android Viewer 打开诊断日志后，可用 `adb logcat -d -s RelaxDesk:I` 读取 `first_frame_presented` 与 `adaptive_path`。用同一 `correlation_id` 配对。一轮重连生成新的关联 ID，首帧行以 `reconnect=True` 标识。路径每秒观察一次，短于采样周期的变化可能不会单独出现。

Windows 和 Android Viewer 的 `ice_recovery_gather`、`ice_recovery_nomination` 和 `ice_recovery_quic` 使用同一连接关联 ID，并记录 ICE 提议序号。`result=staged` 表示 QUIC 视频通道已准备就绪，实际出画路径仍以 `adaptive_path` 为准。

汇总报告的 `ice_recovery_stages` 按平台、阶段和结果给出观察次数，包括本机 ICE agent 不可用、候选收集、提名及 QUIC 准备就绪。同一 Viewer 连接中，同一提议的同一阶段只计一次。各阶段计数可用于定位样本在哪一步中止，实际直连仍按观察到的视频路径统计。

`--relay-background-ice-quic-failure <Host.exe>` 在提名成功后注入 QUIC 建立失败。Viewer 为同一次提议记录 `nomination result=nominated` 和 `quic result=failed`，TCP 视频和原业务通道继续工作。

同一场景的 Viewer 日志可用 `python scripts/summarize-adaptive-first-frames.py <log> [<log> ...]` 汇总。输出按平台及首次连接或重连分组，给出观察到的首帧样本数、p50/p95 和首帧时的路径分布。导出 Android 日志请使用 UTF-8。另行记录未出画的连接、失败阶段和切换操作时刻，才能统计成功率和切换耗时。

新版 Windows `connect-start` 和 Android `connect_start` 行记录关联 ID 与重连标记。汇总同时统计记录到起点的尝试及其中没有匹配首帧的数量。截取不完整、放弃连接或诊断中途关闭都可能只留下起点，因此该计数需要与现场逐次记录核对。

首帧前抛出的连接或媒体错误可用 Windows `first-frame-failure` 或 Android `first_frame_failure` 行定位。按 `correlation_id` 关联同一尝试，记录 `stage` 和 `error_type`。诊断只记录阶段和异常类型，用户主动取消可能只留下起点。

汇总中的 `failures_without_first_frame` 按阶段和异常类型统计明确的首帧前失败，`starts_without_outcome` 统计既无首帧又无明确错误的起点。后者包括取消或日志截断，需与现场记录核对。

`observed_path_changes` 按视频或控制汇总同一个连接内观察到的路径变化，并按会话协商完成后的时间给出 p50/p95。首条路径记录是观测起点，重连使用新关联 ID，无法关联的记录另计。切换耗时仍需与断网或恢复的操作时刻配对。

`paths_observed_on_logged_starts` 以同组有起点记录的尝试为分母，按视频和控制统计曾观察到各路径的尝试数。`any_direct` 合计每条通道至少观察到一次直连的尝试，同一尝试切换到多种直连路径也只计一次。先用现场逐次记录核对起点、未出画记录和观测窗口，再用这些计数计算该场景的直连成功率。

`first_direct_after_relay_first_frame` 分别汇总首帧时仍走 Relay 的视频或控制通道，报告后续观测到直连的次数及从首帧到首次观测直连的 p50/p95。时间包含 Viewer 的观测采样间隔。首帧已经走直连的通道无需计入这一升级指标。

`dotnet <RelaxDesk.Tests.dll> --relay-wpf-denied-first-frame <Host.exe> <Viewer.exe>` 在本机合成 Host 上拒绝首次审批。测试要求 WPF 不呈现任何帧，并核对起点和 `awaiting-approval` 失败日志使用同一关联 ID。

校验 Windows 角色 ZIP 时，可向 `scripts/verify-role-packages.ps1` 同时传入 `-TestsApplication` 和 `-VerifyFirstFrameDiagnostics`，在解包后的版本上运行上述用例。

## 阶段验收状态

| 阶段 | 已运行的证据 | 仍需验证 |
| --- | --- | --- |
| P0-A 双栈与候选 | `build/adaptive-acceptance-audit/host-listen.txt` 与 Windows ZIP 的 IPv6 文件、控制回退检查 | 双机 IPv4-only、IPv6-only、双栈和实际网卡变化 |
| P0-B 设备记录与受控发现 | `device-profile-migration.txt`、合成 Host 的目录候选查询和离线指定直连、Android 迁移与固定证书回环、平板目录停机后的备用地址直连及手工换用 IPv6 | Host 网卡重新分配 IP 后的候选自动发现 |
| P0-C 自动选路与 ICE | `loopback-relay.txt`、`quic-streams.txt`、原生 ICE 回归和 30 轮测量 | 普通 NAT、双 NAT、CGNAT、严格 NAT、禁 UDP、Tailscale 直连及 DERP |
| P1-D 活跃路径升级与回退 | ZIP 校验的控制迁移与回滚、WPF 路由恢复、文件续传 SHA-256、30 组 WPF 首帧对照、Android 到 Windows 11 Home 的真实桌面和 Wi-Fi 恢复 | Windows Viewer 与 Home/Server 双机、跨国高延迟和丢包、Android Wi-Fi 与移动网络切换；路由器自动映射属可选项，目前为只读发现 |
| P2 额外穿透评估 | 已记录本机失败分类和回退原因 | 先按真实网络矩阵采集失败数据，再评估附加穿透技术 |

Windows `d0f6787` 包完成 90 项解包断言，Host ZIP 为 126,599,251 字节，Viewer ZIP 为 43,726,284 字节。报告 `build/adaptive-mf-fallback-role-verification/result.json` 将 Home 双机、UAC/SCM 操作和物理捕获输入标记为未测。Android 的 ARM64 发布构建和预签名 APK 检查已在本机执行，带原生 ICE 的安装、自检及切网仍待设备或 Linux runner 验证。模拟器 API 35 尝试受离线及 WHPX 分区错误阻塞，详见 `build/adaptive-api35-emulator/result.json`。

包含证书交接修复的 Windows `5522068` 包完成 87 项解包断言，跳过机器级服务预览。Host ZIP 为 126,246,544 字节，Viewer ZIP 为 43,373,291 字节。报告为 `build/adaptive-final-identity-full-verification/result.json`，涵盖原生 ICE、切网后重新提名、IPv6 文件续传、控制迁移与回退、审批拒绝和首帧统计。

Android ARM64 与 x86_64 原生包均已从锁定源码交叉编译，并通过 ELF 架构、导出符号、通知及 APK 签名检查。为排除 API 35 Play 商店平板镜像的影响，本机另用校验过的 Google APIs API 36 x86_64 revision 7 镜像冷启动独立 AVD。单核软件模式等待 240 秒后仍停在 ADB offline，未进入安装及应用自检。启动结果为 `build/adaptive-emulator-alternate-image/boot-result.txt`。需要可正常启动的模拟器执行 x86_64 自检，以及 ARM64 真机验证实际加载和切网。

将官方 Windows 模拟器从 37.2.12 换为单独解压的稳定版 37.3.10 后，API 36 镜像仍无法启动。WHPX 创建分区时返回 `0xC0350005`，显式启用 TCG 软件模式后模拟器以 `0xC0000005` 退出。两次均未进入 APK 安装。见 `build/adaptive-emulator-version-comparison/accel-on-errors.log` 和 `tcg-result.txt`。

随后在 Samsung SM-X510 平板（ARM64，API 36）安装 `cc9639d` 原生 APK。「检查原生 ICE 和 QUIC」返回 `diag_ice_runtime_ok`。通过临时 ADB TCP 反向转发连接仅监听回环的 Windows 合成 Host，平板校验证书、完成设备证明及审批并呈现 TCP/TLS 首帧。该次会话协商完成至首帧为 385 ms，尝试开始至首帧为 6,256 ms，后者包含证书确认及审批。测试结束后移除转发。日志为 `build/adaptive-tablet/native-runtime.log` 和 `build/adaptive-tablet/first-frame.log`。仍需用正常 LAN 路径验证 QUIC 视频、活跃 ICE 升级和实机切网。

同一台平板经限制来源的局域网转发器访问仅监听回环的合成 Host，两次呈现了 TCP/TLS 首帧，协商完成至首帧分别为 195 ms 和 208 ms。加入初始选路原因日志后，复测记录 `fallback=udp-attach-failed`，说明 Viewer 收到了 QUIC 提议，但附件绑定未完成。该测试使用转发器，当前日志无法进一步归因于端点还是转发器。见 `build/adaptive-tablet-quic/device-paths.log` 和 `build/adaptive-tablet-quic-diagnostics/tablet-result.log`。

细分原生启动错误后，平板通过相同夹具复测，记录 `connect_step=media-quic-handshake-or-binding`。本次失败发生在原生打开调用返回之后，随后 TCP/TLS 会话建立。日志为 `build/adaptive-tablet-quic-stage/tablet-result.log`。

读取原生传输关闭状态后，平板复测记录 `media-quic-handshake-status-0000005C`，TCP/TLS 仍能建立。转发器已绑定 Host 提供的 UDP 端口，未观察到平板的 QUIC 数据报。另在平板 ADB shell 测试了十一项 UDP socket 配置，均成功。状态值 92 尚不足以确定产生原因。日志位于 `build/adaptive-tablet-handshake-status/`。

将仓库原生 QUIC 探针与同一 ARM64 客户端库在平板 ADB shell 内运行，客户端和服务端均使用设备自身的回环地址。数据报、RTT 统计、可靠流往返和关闭通过，替换后的证书固定值被拒绝。探针及临时证书已从平板清理。此结果验证原生库能在设备上完成握手与传输；应用进程到 Windows 的实验仍未完成 QUIC 握手。见 `build/adaptive-tablet-native-loopback/result.log`。

进一步让同一 ARM64 原生客户端通过实际 LAN 直连 Windows 临时 QUIC 监听器。使用固定的临时证书完成握手，双向交换测试数据报，可用数据报预算为 1,187 字节。该测试独立于应用的视频会话和转发器，日志为 `build/adaptive-native-lan/result.log`。直接连接合成 Host 的应用用例仍受该测试模式的回环限制，未进入视频协商。真实桌面验收仍走 Host 窗口的共享与审批流程。

使用一次性合成 Host 构建完成应用端 LAN 直连。该测试构建限定本机监听地址、平板来源地址及随机测试凭据，未使用转发器或真实桌面。平板校验 Host 指纹并完成设备证明及审批，视频和控制均为 `DirectQuic`，协商完成到 H.264 首帧为 214 ms，原生 RTT 为 17,116 µs。结果为 `build/adaptive-tablet-scoped-lan/device-path.log`。临时监听改动未进入源码提交或正常交付包。该结果仅覆盖 LAN 直连，真实桌面、ICE 升级和切网仍有独立验收项。

用相同的受限合成 LAN 场景复测媒体回退。在平板显示 QUIC 首帧后，夹具停止发送 UDP 视频和视频心跳，同时保留 QUIC 控制。平板记录 `udp-datagrams-silent`，视频变为 `DirectTcp`，控制保持 `DirectQuic`，且未发起新连接。发出停止信号到测试端看到路径变更约 6.45 秒，包含日志轮询时间。见 `build/adaptive-tablet-lan-fallback/result.log`。该测试未切换实体网卡。

平板使用临时 HTTPS 目录和 Relay 连接仅监听回环的合成 Host。平板核对目录及 Host 证书，完成设备证明及审批，从协商完成到 Relay 首帧为 194 ms。第一轮 ICE 提名并成功准备 QUIC，首帧后约 410 ms，媒体读取日志切到 UDP。同一关联 ID 随后记录 `PeerQuic` 视频及 `Relay` 控制。目录使用独立的临时数据库，测试后关闭。见 `build/adaptive-tablet-ice/tablet-retry.log`。该结果覆盖同一 LAN 上的真实 Android 后台 ICE 升级，跨 NAT 和实体切网仍需验证。

同一平板在 Relay 空闲限时设为 30 秒的夹具中，ICE 升级后保持 `PeerQuic` 路径 35 秒。随后合成 Host 停止发送 UDP 视频和媒体心跳。平板在原连接关联 ID 上观察到视频回到 Relay，控制路径仍为 Relay。发出中断信号至测试端观察到回退为 5,980 ms，含日志轮询。见 `build/adaptive-tablet-ice-fallback/tablet-retry.log`。这次注入只作用于合成视频通道，未改变实体网络。

再次运行该夹具，并在确认 Relay 恢复后解除 UDP 视频中断。平板记录第二次 ICE 提名成功，原连接关联 ID 再次显示 `PeerQuic` 视频和 `Relay` 控制。从停止 UDP 到观察到 Relay 回退为 7,139 ms，从解除中断到观察到再次升级为 14,685 ms，均包含测试端日志轮询，后者也包含重试等待。见 `build/adaptive-tablet-ice-reupgrade/tablet-retry.log`。

同一台 Samsung SM-X510（ARM64，API 36）安装 `2ed9929` 发布构建，通过 USB ADB 操作平板 Wi-Fi，与同一 LAN 的 Windows 合成 Host 经临时目录及 Relay 建立会话。确认视频为 `PeerQuic`、控制为 `Relay` 后关闭 Wi-Fi。测试端在 3,753 ms 后观察到 Wi-Fi 关闭及 Viewer 进入重连。重新启用 Wi-Fi 后，合成 Host 核对了原设备密钥并批准仅重连请求，Viewer 在 9,345 ms 后恢复 Relay 画面，协商完成至重连首帧为 89 ms。首帧后 913 ms，Viewer 再次观察到 `PeerQuic` 视频与 `Relay` 控制。外部时长包含日志轮询。这是同一 Wi-Fi 的单次断开与恢复，使用合成桌面。见 `build/adaptive-tablet-ice/tablet-network-loss.log` 和 `build/adaptive-tablet-ice/tablet-network-loss-reconnect.log`。

在同一平板的 `2ed9929` 发布构建中添加手工 LAN 地址，连接仅允许该平板来源的临时合成 Host。首次校验并保存 Host 指纹后，停止并重启 Viewer，从保存的设备卡片重新连接。两次均无目录或 Relay 参与，Host 验证了同一平板设备密钥，第二次连接沿用已保存的 Host 指纹。两次的视频与控制均为 `DirectQuic`，协商完成至首帧分别为 207 ms 和 170 ms。见 `build/adaptive-tablet-quic/tablet-saved-direct.log`。

同一平板通过设备 ID 保存测试目录及手工 LAN 备用地址。首次经 Relay 校验并保存 Host 指纹，协商完成至首帧为 176 ms。随后关闭 Viewer 和临时目录，确认目录监听端口不可达，启用仅允许该平板来源的 TCP 转发连接回环合成 Host。重启 Viewer 并打开原设备卡片，沿用已保存的 Host 指纹，Host 验证同一平板设备密钥。视频与控制均为 `DirectTcp`，协商完成至首帧为 151 ms，尝试开始至首帧为 1,097 ms。夹具在关闭会话时记录了转发连接重置。见 `build/adaptive-tablet-ice/tablet-directory-offline-after-trust.log`。

另一次平板测试先经可用目录和 Relay 信任同一合成 Host。关闭目录后，在原设备卡片中把手工备用端点改为同一 LAN IP 的新端口。新端口上的转发器仅接受平板来源，原端口未对平板开放。保存后打开原卡片，转发器接收到平板连接，Host 验证同一平板设备密钥，Viewer 沿用已有 Host 指纹。视频和控制均为 `DirectTcp`，协商完成至首帧为 173 ms，尝试开始至首帧为 1,146 ms。见 `build/adaptive-tablet-ice/tablet-directory-address-move.log`。此项覆盖离线手工更换备用端口。

在同一双栈 LAN 上，把已信任目录设备的原 IPv4 备用端点手工改成 Windows 主机的 IPv6 地址与新端口。编辑时目录已停止。新端口使用仅允许平板 IPv6 来源的 IPv6-only TCP 转发器，后端是同一回环合成 Host。转发器收到平板的 IPv6 连接，Host 核对原平板设备密钥，Viewer 沿用已保存的 Host 指纹。视频和控制均为 `DirectTcp`。从尝试开始至首帧为 1,563 ms，协商完成至首帧为 171 ms。两台设备保持双栈，覆盖手工更新后使用 IPv6 传输的应用场景。见 `build/adaptive-tablet-ice/tablet-directory-ipv6-move.log`。

使用同一 ARM64 平板和 `2ed9929` Windows 发布包的回环合成 Host，通过临时 HTTPS 目录及 Relay 建立控制会话。测试后端禁用 UDP，仅向该平板开放 Host 通告的 TCP 候选。控制从 `Relay` 迁到 `PeerTcp`，首帧时视频和控制均为 `PeerTcp`，协商完成至首帧为 580 ms。夹具关闭最后建立的直连 TCP 流后，平板在同一关联 ID 上报告控制回到 `Relay`，视频仍为 `PeerTcp`，未发起新连接。从关闭到测试端观察到回退为 2,842 ms，含日志轮询。见 `build/adaptive-tablet-ice/tablet-direct-control-migration-retry.log`。触摸或按键在切换前后的释放仍需真实桌面验证。

合入 Android 默认网络地址监听后，在同一平板复跑实体 Wi-Fi 断开与恢复。关闭 Wi-Fi 至观察到重连为 3,077 ms，重新启用至观察到 Relay 首帧为 10,722 ms，均含日志轮询。Host 使用原平板设备密钥批准仅重连请求，协商完成至首帧为 126 ms。见 `build/adaptive-tablet-ice/tablet-network-loss-address-watch.log`。同句柄地址更新由 `--host-listen` 和 `--quic-streams` 的自动化测试覆盖，真机测试使用了 Wi-Fi 开关。

`3469183` 的 Windows x64 Host 和 Viewer ZIP 完成 88 项独立解包断言，包含 ICE 重新提名、UDP 回退、控制迁移、IPv6 附件和文件续传。跳过机器级服务预览，报告为 `build/adaptive-address-watch-windows-verification/result.json`。Host 和 Viewer ZIP 分别为 126,252,165 和 43,374,673 字节。同一源码的 ARM64 与 x86_64 APK 均通过原生载荷、签名和 ZIP 对齐检查，ARM64 还通过 ELF 16 KiB 对齐检查，且平板已安装 APK 的 SHA-256 与该包一致。x86_64 未执行设备运行验证。

Samsung SM-X510 上的 ARM64 诊断构建通过临时目录和 Relay 播放合成 Host 的音频。`audio_first_write` 记录 AudioTrack 接受首批样本，`recovery_attempt=0`，与画面首帧使用同一关联 ID。见 `build/adaptive-tablet-ice/tablet-audio-playback.log`。`--audio-recovery-tls` 的 26 项检查覆盖 TLS 音频重接契约和身份检查。

复测中，回环 `test-audio` Host 启用 `RELAXDESK_TEST_AUDIO_CUT_FILE`，在平板出画且 AudioTrack 首次写入后创建标记文件，关闭首条音频 TCP 流。平板通过 Relay 重新绑定音频，AudioTrack 在同一关联 ID 上记录 `recovery_attempt=1`，未发起新会话。从写入标记到观察到新音频写入为 3,010 ms，含日志轮询。见 `build/adaptive-tablet-ice/tablet-audio-reattach.log`。该测试验证 AudioTrack 接受样本，扬声器的物理输出仍待采样。

可用 `dotnet <RelaxDesk.Smoke.dll> <Host.exe> --audio-recovery-smoke` 复测合成 Host 的实际音频中断处理。用例在回环 TCP 上完成证书固定、密码和设备证明及一次审批，确认新音频第一个样本标记为不连续，旧提议不可重复使用，原控制流仍能返回心跳且原视频序号继续增长。

校验角色 ZIP 时，传入当前版本的 `-SmokeApplication` 及 `-VerifyAudioRecovery`，可对从 ZIP 解压的 Host 执行同一检查。[角色包验证依赖](#mstsc-对齐双机复测)。

传入 `-VerifyDirectQuicReconnect` 可对解包后的 Host 检查 TCP 首帧之后的直连 QUIC 视频升级、原 TCP 控制流及显式 TCP 模式。

`82d126e` 的 Windows Host 和 Viewer ZIP 完成 89 项断言，包含 `packaged-audio-recovery`。Host 和 Viewer ZIP 分别为 126,252,894 和 43,374,650 字节。报告为 `build/adaptive-audio-verified-windows-retry/result.json`，机器级服务预览未运行。同源码 ARM64 和 x86_64 APK 通过原生载荷、签名和 ZIP 对齐检查。使用 ARM64 APK 与新 Host 包在 Samsung 平板复测，音频恢复在同一会话内完成，从注入中断到观察到 AudioTrack 写入为 3,566 ms（含日志轮询）。见 `build/adaptive-tablet-ice/tablet-audio-reattach-release.log`。x86_64 未执行设备运行验证。

使用 `82d126e` Windows Host 与 ARM64 APK，在 Samsung SM-X510 的同一 LAN 上完成 30 次独立连接。每次重启 Viewer、复用已确认的 Host 指纹、验证同一平板设备密钥并通过测试夹具审批。临时目录每 20 秒续租，上一轮合成 Host 重新监听后才开始下一轮。首次证书确认所在校准轮单独保留。30 次均通过 Relay 出画，随后视频均观察到 `PeerQuic`，控制继续走 Relay。协商完成至首帧 p50/p95 为 159/210 ms，尝试开始至首帧为 2,778/3,102 ms，首帧至首次观察到视频直连为 852/1,859 ms。升级数字包含路径轮询。更早的预跑因夹具未续租而中断。正式运行的原始日志为 `build/adaptive-tablet-ice/tablet-first-frame-renewed.log`，汇总为 `build/adaptive-tablet-ice/tablet-first-frame-renewed-summary.json`。该结果只覆盖同一 LAN 的合成桌面和初次连接。

在同一平板、局域网及 `82d126e` 发布包上，使用 `RELAXDESK_DISABLE_BACKGROUND_ICE=1` 复测启动 ICE。限时夹具在第 29、30 次未出画前结束，前 28 次均成功，首帧时视频和控制均走 `PeerQuic`。成功样本中，从发起连接至首帧 p50/p95 为 3,189/3,833 ms，协商完成至首帧为 159/175 ms。前述后台 ICE 样本的对应结果为 2,778/3,102 ms 和 159/210 ms。该对照按顺序分轮进行，报告保留两个无首帧记录，无法用来比较两种模式的成功率。见 `build/adaptive-tablet-ice/tablet-first-frame-startup-ice.log` 和 `build/adaptive-tablet-ice/tablet-ice-first-frame-comparison.json`。

加入 Android 默认网关及接口监听后，`--host-listen` 和 `--quic-streams` 验证了同一接口和 IP 下网关变更的失效与通知逻辑。ARM64 平板复测同一 Wi-Fi 断开恢复，合成 Host 核对原设备密钥，重新启用 Wi-Fi 到观察到 Relay 首帧为 13,848 ms，含日志轮询。该实测使用 Wi-Fi 开关。见 `build/adaptive-tablet-ice/tablet-network-loss-default-link.log`。

用同一 `82d126e` Host 和 ARM64 APK 补采启动 ICE 组缺少的两次连接，两个样本均以 `PeerQuic` 出画。合并前 28 个有效样本后，启动 ICE 与后台 ICE 各有 30 个有效样本。发起连接至首帧的 p50/p95 分别为 3,189/3,833 ms 和 2,778/3,102 ms，协商完成至首帧分别为 159/175 ms 和 159/210 ms。本次补采为独立批次，原夹具超时的两个记录保留在原始日志中。该对照只报告有效样本的时延。补采日志为 `build/adaptive-tablet-ice/tablet-first-frame-startup-ice-supplement.log`，合并汇总为 `build/adaptive-tablet-ice/tablet-ice-first-frame-comparison-30.json`。测试后已恢复平板原先使用的 APK。

使用新版 Relay 转发计数器测量 Samsung SM-X510 的合成桌面会话。平板先通过 Relay 出画，从协商完成至首帧为 180 ms，之后视频升级为 `PeerQuic`，控制保留 `Relay`。升级后的 6 秒观测窗口内，Host 到 Viewer 的 Relay 视频计数保持在 26,635 字节，控制计数从 8,191 增到 8,820 字节。该窗口只衡量下行字节。见 `build/adaptive-tablet-ice/tablet-relay-video-bytes.log`。

将 `cdb0eec` 的 Relay 发布为独立进程后，通过回环 HTTPS/WSS 完成内层 TLS、合成 Host 画面和输入、文件 SHA-256 续传、备用目录重连和断开测试。对同一 SQLite 文件重启进程后，健康端点正常且目录 UUID 保持一致。本轮运行在 Windows，Docker 不可用。发布包为 `build/RelaxDesk-Relay-cdb0eec.zip`，报告在 `build/adaptive-relay-publish-verified/`。

将 `d800f09` 的 Relay 从 `build/RelaxDesk-Relay-d800f09.zip` 解包后作为独立 Windows 进程运行。`--relay-container` 使用临时证书校验回环 HTTPS/WSS，验证目录 ID 不匹配会停止别名回退、主目录不可用时同指纹别名接管控制和附件，以及文件中断后的 SHA-256 续传。复用 SQLite 文件重启后目录 UUID 保持一致。报告为 `build/adaptive-relay-d800f09/wss.log` 和 `build/adaptive-relay-d800f09/restart.log`。

用 `e95ed72` ARM64 Viewer 在平板建立只含设备 ID 的记录，未填写主直连或备用地址。合成 Host 在获准 Relay 会话上通告 TCP 候选，第一次首帧是 `PeerTcp` 视频和 `Relay` 控制。关闭会话和临时目录，确认目录端口不可达，再在同一个 Viewer 进程中打开原卡片。平板沿用固定 Host 证书指纹，Host 验证了同一设备密钥。第二次视频和控制均走 `DirectTcp`，尝试开始至首帧 1,122 ms，协商完成至首帧 357 ms。TCP 转发夹具仅接受测试平板来源，连接同一个回环合成 Host。该实测覆盖内存候选离线复用，缓存续期另由 `--relay-host` 的模拟时钟验证。见 `build/adaptive-tablet-ice/tablet-offline-learned-candidate.log`。

另一轮测试沿用上述平板和夹具，确认只含设备 ID 的记录在目录关闭时可在原 Viewer 进程内复用候选，从发起连接至 `DirectTcp` 首帧为 1,226 ms。随后完全重启 Viewer，在目录仍关闭且 Host 直连端口仍开放时打开同一张卡片。设备记录仍存在，新进程的连接在候选阶段失败，未出画。该实验验证已学习的地址只在进程内保留。见 `build/adaptive-tablet-ice/tablet-offline-cache-lifecycle.log`。

Host 将 RTT 纳入初始及恢复 QUIC 路径的定时质量采样后，核心回归和 `--relay-background-ice-delay` 通过。每方向注入 180 ms 延迟，恢复后的 UDP 观测窗口收到 86 帧，夹具队列丢包为零。切断 UDP 后约 747 ms 回到同一会话的 Relay 视频。见 `build/adaptive-relay-publish-verified/quic-rtt-delay-regression.log`。此项使用本机原生 QUIC 与合成视频。

`056d8e4` Windows Host 和 Viewer ZIP 通过 95 项独立解包断言。首次运行把 Relay 文件计数误用于文件走直连的 WPF 用例，修正测试后完整复跑通过。报告为 `build/adaptive-056d8e4-windows-verified-retry/result.json`，机器级服务预览未运行。对应 ARM64 与 x86_64 APK 均通过原生载荷、签名和 ZIP 对齐检查，ARM64 另通过 ELF 16 KiB 对齐检查。同版 Windows Host 与 ARM64 APK 在平板复测通过，合成桌面先经 Relay 出画并升级到 `PeerQuic`，恢复 Wi-Fi 后 13,283 ms 重新出画，含日志轮询。见 `build/adaptive-tablet-ice/tablet-network-loss-056d8e4.log`。

## Windows 11 Home 真实桌面

2026-12-04 在同一 LAN 用 Samsung SM-X510（ARM64，API 36，`82d126e` APK）连接 Windows 11 Home 的物理桌面。操作者在 Host 本机与平板核对 TLS 指纹并批准共享，确认平板出画。日志显示视频和控制均为 `DirectQuic`，首帧 QUIC RTT 为 4,909 µs，尝试开始至首帧为 21,420 ms（包括用户确认与审批），协商完成至首帧为 6,972 ms。Host 的确切构建与显示配置未采集。见 `build/adaptive-tablet-ice/tablet-real-home-session.log`。

操作者将焦点放到 Host 的空白记事本后，平板通过会话发送约定的键盘事件，操作者确认文字完整显示。随后使用 USB ADB 短暂关闭平板 Wi-Fi，5,822 ms 后观察到重连。打开 Wi-Fi 后 9,817 ms 恢复真实桌面首帧，重连视频和控制均为 `DirectTcp`，协商完成至首帧为 562 ms。外部时长含日志轮询。测试结束后从平板正常返回设备列表，Wi-Fi 已启用。见 `build/adaptive-tablet-ice/tablet-real-home-wifi.log`。该次真实桌面测试仍需补充 Windows Viewer、触控和跨 NAT 数据。

在 Windows 11 Home 重新部署 `994e351` 并批准平板连接后，复测 DirectQuic 会话的 Wi-Fi 断开恢复。初次脚本检测到了一个已结束会话的旧首帧，超时退出并恢复 Wi-Fi。随后在再次出画的会话上执行用例。关闭 Wi-Fi 到观察到重连为 6,014 ms，重新开启到观察到 `DirectTcp` 首帧为 9,758 ms。该首帧后 5,482 ms，Viewer 在同一重连关联 ID 上报告视频切为 `DirectQuic`、控制维持 `DirectTcp`。外部时长包含日志轮询，测试后已断开且 Wi-Fi 已启用。见 `build/adaptive-tablet-ice/tablet-real-home-direct-upgrade-retry.log`。

同版 Windows Host 和 Viewer ZIP 通过 91 项解包回归断言，包含直连重连升级和显式 TCP 模式。机器级服务预览未运行。见 `build/adaptive-direct-reconnect-windows-results/result.json`。

扩展后的 `--direct-quic-reconnect upgrade` 另在 QUIC 视频开始后丢弃该路径全部下行 UDP 数据报，检查原 TCP 视频流收到序号递增的关键帧，并在原控制流上收到心跳回执。此扩展已对同一 ZIP 解包后的 Host 单独运行通过。故障注入使用本机回环夹具。

回退后继续读取 TCP 视频，并等待 Host 发出新序号和新票据。新 UDP 路径恢复后，同一控制会话收到了第二次 QUIC 视频升级的新关键帧。通过 `-VerifyDirectQuicReconnect` 校验角色 ZIP 时也要求上述再次升级证据。

`--direct-quic-reconnect cancel` 在收到 TCP 首帧后立即终止 Viewer 会话，要求 Host 在 4 秒内报告该会话已结束并重新监听。此检查已对解包后的 Host 通过，并纳入 `-VerifyDirectQuicReconnect`。

`--direct-quic-reconnect probe-failure` 在 TCP 重连出画后令 Viewer 的第一次 QUIC 附件探测失败。Viewer 在原控制流返回零预算，继续从原 TCP 视频流读帧并接收心跳回执。此检查已对同一 ZIP 解包的 Host 通过，纳入 `-VerifyDirectQuicReconnect`。

用当前验证器对 `994e351` Windows Host 和 Viewer ZIP 完整复跑，通过 95 项断言，涵盖上述同会话再次升级、取消及探测失败。机器级服务预览未运行。报告为 `build/adaptive-current-package-acceptance/result.json`。同版 ARM64 和 x86_64 APK 通过签名和 ZIP 16 KiB 对齐检查，ARM64 的 11 个原生库也通过 ELF 对齐检查。x86_64 仍待设备运行验证。

重新部署 Windows 11 Home Host 后，在同一 Samsung 平板上再次验证真实桌面断网恢复。操作者在 Host 本机批准连接，视频和控制均以 `DirectQuic` 开始。USB ADB 关闭 Wi-Fi 后 5,349 ms 观察到重连，重新打开 Wi-Fi 后 10,034 ms 收到 `DirectTcp` 首帧。首帧后 5,575 ms，同一重连会话把视频升级至 `DirectQuic`，控制继续走 `DirectTcp`。外部计时含日志轮询。Wi-Fi 已恢复，保留平板会话供现场查看。此次未核对 Host 构建号。日志为 `build/adaptive-tablet-ice/tablet-real-home-redeployed-wifi.log`。

2026-12-05 在同一 LAN 使用独立的 Windows WPF Viewer `994e351` 连接 Windows 11 Home 的物理桌面。操作者完成连接并确认出画。本机有 6 条由该 Viewer 进程持有并连接目标 Host 的 TCP 流。首帧为 2560×1440，视频和控制均为 `DirectTcp`。从尝试开始至首帧为 4,871 ms，协商完成至首帧为 1,676 ms。以上为单次样本。Host 构建号未核对。见 `build/real-home-wpf-acceptance/direct-tcp-first-frame.log` 和 `direct-tcp-summary.json`。

操作者随后通过 Windows Viewer 向 Windows 11 Home 被控端的记事本输入 `relaxdesk wpf test`，确认整行文字完整显示。至此，同一 LAN 上的 Windows Viewer 双机验收已覆盖真实桌面出画和键盘输入。

## 手机热点与固定网络跨网验收

2026-12-05，Windows 11 Home 物理桌面保留在原网络，Samsung SM-X510 平板改接手机热点。通过已核对证书的公网 `d800f09` Relay 查询设备并建立端到端 TLS。两次尝试中，首次在 `password-request` 阶段出现 `IOException`，未出画。第二次完成 Host 本机审批，从尝试开始至首帧为 11,960 ms（含审批），从协商完成至首帧为 4,030 ms。

第二次连接先由 Relay 建立控制，随后观察到视频和控制均走 `PeerTcp`。直连视频中断后，同一会话经 Relay 收到首帧，控制仍走 `PeerTcp`。两轮后台 ICE 均完成提名和 QUIC 准备，观测期间没有记录 `PeerQuic` 出画。此项覆盖单次成功的跨网出画和视频 Relay 回退，未识别具体 NAT 类型或 TCP 候选来源。见 `build/real-cross-nat-acceptance/tablet-hotspot.log` 和 `tablet-hotspot-summary.json`。

随后核对 `994e351` Host 日志。首次出画的会话中，Host 四次均接受了 QUIC 恢复探测，数据报预算为 1,187 字节。第四次探测通过约 3.06 秒后，Host 记录 `udp-recovered-persistent-loss` 并回到可靠视频路径。此日志可由 Host 的丢包策略或收到了 Viewer 的回退请求且当时已观察到丢包触发。前三次没有明确的回退原因，也没有接收端成功切换的视频记录。之后两次自动重连均从 Relay 出画，三次 QUIC 恢复探测预算均为零。双方收集日志没有 STUN 反射候选。现有日志无法确定持续丢包的网络成因，或量化 Host 版本差异。追加证据为 `build/real-cross-nat-acceptance/host-quic-filtered.log` 和 `tablet-hotspot-followup.log`。

随后将 Host 更新为 `056d8e4`，操作者确认沿用原热点、Relay 和画质设置。获准会话从尝试开始至首帧为 7,659 ms（含审批），从协商完成至首帧为 2,610 ms。初始直连 TCP 视频在首帧显示前中断，首帧的视频和控制均走 Relay。协商完成后约 68 秒内四次 ICE 提名及 QUIC 准备成功，Viewer 仍未观察到 QUIC 视频接管。新版复现了旧版的主要症状。每版一次现场成功连接，不能据此比较速度或成功率。新版 Host 发送侧日志待收集。见 `build/real-cross-nat-acceptance/tablet-hotspot-056d8e4.log`。

补收新版 Host 日志后按尝试顺序与平板对齐。四轮探测均获 Host 接受，数据报预算均为 1,187 字节。第 1、3、4 轮在探测成功后分别约 5.01、3.00、3.01 秒记录 `udp-recovered-persistent-loss`。第 2 轮未记录明确的回退原因。平板首帧及后续采样仍为 Relay 视频。两版均观察到探测成功后因视频路径丢包回退，日志未定位丢包发生在哪一段网络。新版 Host 摘录为 `build/real-cross-nat-acceptance/host-quic-056d8e4-filtered.log`。

诊断版 `4abe905` 在原热点和 Relay 上取得一次分片证据。平板从 Relay 出画后，在第一次 QUIC 恢复中收到 150 个非保活数据报。接收端丢弃了 7 个未完成的组帧，完成的 5 帧均为 H.264 非关键帧。在等待完整关键帧期间超时，视频继续走 Relay。其中帧 14 收到 24/31 个分片，帧 15 收到 12/65 个分片。Host 同帧提交记录待收集。另一次独立连接协商使用 `DirectQuic`，采样时没有记录首帧。见 `build/real-cross-nat-acceptance/tablet-hotspot-4abe905.log`。

用本机 `4abe905` Host 替代另一台被控端，平板继续使用同一手机热点和公网 Relay。本机完成设备证明、TOTP 和人工批准。按恢复轮次和帧序号对齐双端日志，第一轮帧 70 及第二轮帧 665 均由 Host 向 QUIC 提交全部 18 片，平板在组帧淘汰时均只收到 17 片，两轮最终等待关键帧超时并保留 Relay 出画。日志还不能区分提交后未实际发包、链路丢失、接收侧丢弃和错过组帧窗口。两台设备的 Host 实验独立，不将本机帧号与远端 Windows 11 Home 的帧号混用。见 `build/real-cross-nat-acceptance/host-localhost-4abe905.log` 和 `tablet-localhost-4abe905.log`。

本机 `2fefbf5` Host 与原热点平板执行同一会话的三点采样。Windows Npcap 在 Intel 以太网接口采集发往平板 IPv6 的 UDP 指纹；平板未 root，在 libjuice 接收回调记录指纹并在视频组帧入口记录已淘汰帧的后到分片。记录只保留长度、指纹和诊断元数据。第一轮的 253 个 Host 成功交给 libjuice 的不同 UDP 指纹全部在 Host 网卡捕获点看到，其中 170 个与平板 ICE 接收日志匹配，另 83 个无匹配。两端指纹采样各有上限，不能据此估计整条路径丢包率，也不能区分网络丢失或平板 ICE 回调前丢弃。

同一轮先完整收到 QUIC 关键帧 87，并出画走 `PeerQuic`。帧 120 淘汰时平板已收 5/18 片，随后 114 ms 内记录了该帧 12 个不同后到分片（索引 5 和 7–17），证明有分片到达但错过组帧时机。没有单独确认帧 120 的淘汰触发条件或其余分片去向。随后 Host 记录持续丢包回退，Viewer 留在原会话并恢复 Relay 视频。证据为 `build/real-cross-nat-acceptance/host-packet-trace.log`、`tablet-packet-trace.log` 和 `nic-quic-packet-hashes.log`。

继续用同一本机 Host、手机热点与公网 Relay 对照组帧窗口。150 ms 基线第一轮的 12 条有界淘汰样本中，11 条为到期，1 条为后续帧完成（帧 29，128 ms）。首次观察到 `PeerQuic` 后约 33 秒回到 Relay。仅在恢复所得 QUIC 通道上试验 300 ms：第一轮仍未及时组出可切换的关键帧；第二轮成功切到 `PeerQuic`，约 30 秒后 Host 再报持续丢包并回到 Relay。第二轮中编码目标由 2 Mbps 变为 8 Mbps，且多次动态降码率由编码器报告 `applied=False`，两轮时长不能当作单变量性能比较。300 ms 未纳入代码，保留淘汰原因、帧龄及触发帧号。见 `build/real-cross-nat-acceptance/tablet-retirement-baseline.log`、`tablet-retirement-300ms.log` 和 `host-retirement-300ms.log`。

动态降码率对照使用同一本机 Host、热点、Relay、150 ms 组帧 Viewer 和相同的初始 H.264 设置（2560×1440、30 fps、8 Mbps）。旧 Host 约 4.03 秒后从 QUIC 回到 Relay，期间拒绝 6 Mbps 动态目标。`8d4dc6c` 增加 Media Foundation 返回码、运行时拒绝后的限频编码器重建、首个新关键帧边界及两秒编码字节采样。两次修复版现场连接均完成出画，观测到 QUIC 准备，但未切到 `PeerQuic`，没有触发降码率重建。单独的本机软件 H.264 探针在 8、6 和 2 Mbps 配置下对同一低复杂度素材均约为 0.97 Mbps，运行时调用返回成功。高复杂度合成素材也未验证重建后输出变低。当前证据不足以确定实际拒绝返回码、证实修复后的编码输出下降或宣称热点路径稳定。

高频 Host 诊断移出标准输出后，`3f5ddbb` 通过 `--relay-background-ice-delay`，双向各注入 180 ms 仍接收 88 帧，切断 UDP 后在同一会话回到 Relay。热点对照见 `build/real-cross-nat-acceptance/host-bitrate-baseline.log`、`host-bitrate-async.log` 和 `tablet-bitrate-async.log`。

在 `9b83338` 本机 Host 的已出画 Relay 会话中，使用同一循环合成画面、2560×1440、30 FPS 上限和 H.264，只把目标从 8 Mbps 改为 6 Mbps。原位变更返回 `0x00000001`（`S_FALSE`），随后 Host 重建编码器，并以新关键帧确认 6 Mbps 设置。排除启动窗口后，变更前 6.018 秒编码约 10.89 MB（169 帧，14.47 Mbps），变更后 6.044 秒约 10.76 MB（171 帧，14.25 Mbps）。相邻两秒窗口波动远大于这一次差值，且会话随后重连，因此没有证实实际码率随目标稳定下降。依照分阶段验收，此次未开始降码率后的热点 QUIC 稳定性验证。Host 日志为 `build/real-cross-nat-acceptance/host-bitrate-manual-8to6.log`。

Android `a4a4049` 在 ARM64 平板上通过 APK 原生 ICE 载荷检查和原位安装。已通过真实远控画面的截屏验证解除会话窗口的截屏限制。

在本机 Microsoft software H264 MFT 上以 2560×1440、30 FPS 输入同一个四秒合成画面循环。8 Mbps 和 6 Mbps 各预热 8 秒后各采 900 帧（30 秒）。读回模式均为 CBR。动态写入 6 Mbps 返回 `S_OK`，CodecAPI 平均码率读回 6 Mbps，输出媒体类型的初始平均码率字段仍为 8 Mbps。两段实际编码分别为 126,832,931 和 126,832,992 字节（约 33.82 Mbps）。差值 61 字节全部来自关键帧，非关键帧字节完全相同。

同一画面的短码流用 FFmpeg `trace_headers` 核对实际 H.264 切片初始 QP。PPS `pic_init_qp_minus26` 均为零，8 Mbps 的 3,600 个切片中有 3,495 个 `slice_qp_delta=25`，6 Mbps 的 3,600 个切片全部为 `25`，对应 H.264 8 位亮度初始 QP 51。该压力样本中码率属性已更新，但切片起始量化已到上限，拉长窗口后实际产出仍未下降。此证据只归因于本机软件编码器的指定合成场景，未证明此前的实机 14 Mbps 样本也处于相同 QP 状态。按顺序未开始新一轮热点 QUIC 复测。见 `build/real-cross-nat-acceptance/native-rate-control-30s.log` 和 `native-qp-histogram.log`。

## 本地控制台诊断记录

2026-12-04 在 Windows Server 2022 build 20348 的活动本地控制台运行 `e4d2eb4` x64 Host 包。`--capture-test` 完成 30 次 1920×1080 捕获，p50 为 30.89 ms，p95 为 39.93 ms。匹配原生库的 `--present-diagnose` 对顶层和子窗口各提交 40 次成功的 Present。捕获结果仅输出统计。日志位于 `build/adaptive-console-diagnostics/`。

旧版 `--video-desktop` 自动入口尝试以命令行直接启动真实桌面共享，被 Host 拒绝，未建立会话。真实桌面的端到端验收应从 Host 窗口启动密码共享，由本机操作者批准，再在 Viewer 核对画面和输入。上述控制台诊断未测 Windows Home、物理扫描输出或双机 LAN。

#### 本机 Intel Quick Sync 实机 QP 与发送队列

同一台 Host 通过实际远控会话采集原循环画面，显示器为 DISPLAY2，输出为 2560×1440，设置为 30 FPS、6 Mbps。Intel Quick Sync H.264 MFT 读回 CBR、平均码率和输出媒体码率均为 6 Mbps。对 15,240,567 字节 H.264 码流解析得到 52 个 IDR slice 和 259 个非 IDR slice。均为 8-bit，PPS 的 `pic_init_qp_minus26` 和 slice header 的 `slice_qp_delta` 均为 0，因此 311 个 slice 的初始亮度 QP 均为 26。这个指标不包含宏块级 QP。

随后复测记录到 6 Mbps 目标下的两个尖峰。一个约 2 秒的窗口有 42 次由发送队列丢帧触发的强制关键帧、0 次 Viewer 请求，关键帧 4,826,256 字节，总计 5,564,519 字节（22.24 Mbps）。另一个窗口分别为 50 次和 0 次，关键帧 6,023,972 字节，总计 6,344,960 字节（25.33 Mbps）。在这两段，网络发送积压导致队列丢编码参考帧，Host 连续强制生成更大的 IDR。

Host 在普通桌面 H.264 发送队列已满时等到有空位再采集和编码。修复版实际会话日志没有再出现队列丢帧触发的强制关键帧，但 Relay 积压时实际编码帧率会下降。用 8 Mbps 开始同画面的长对照时，Relay 连接中断，未取得 6 Mbps 配对窗口。该轮不用于判定 8→6 Mbps 及原热点 QUIC 稳定性。聚合诊断见 `build/real-cross-nat-acceptance/host-live-6mbps-qp.log`、`host-live-keyframe-causes.log` 和 `host-live-queue-backpressure.log`，原始码流已删除。

长对照重试中，修复版在同一会话收到 8→6 Mbps 请求。Intel MFT 原位更新返回 `S_FALSE`，读回仍为 8 Mbps；Host 重建后成功读回 6 Mbps，设置确认仍为 30 FPS。重连后的 8 Mbps 窗口实际编码 57 帧/2.005 秒、2,216,843 字节。切换后的完整 6 Mbps 窗口只有 35 帧/2.004 秒、1,855,171 字节，随后 Relay 视频发送再次停止。帧数差异使两个窗口无法用于码率结论。日志为 `build/real-cross-nat-acceptance/host-live-8to6-retry.log`。核心测试通过 19,188 项。

#### 4→2→1 Mbps 实机 USB 直连对照

2026-12-05，在同一台本机 Host 和同一台 Android 平板上，将现有已信任的卡片临时指定为 USB ADB 反向转发端点。Windows 上该 Host 的 48200 端口已建立的对照 TCP 连接两端均为 127.0.0.1。该对照绕过 Relay，平板保持连接原热点。使用同一 4 秒循环画面的 DISPLAY2，输出 2560×1440，30 FPS 上限。排除画面启动或每次切换后的前 8 秒，按 Host 两秒统计窗连续取至少 30 秒。

| 目标码率 | 秒 | 编码帧数 | 实际 FPS | 编码字节 | 实际 Mbps | 字节/帧 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| 4 Mbps | 30.300 | 848 | 27.987 | 37,803,037 | 9.9810 | 44,579.1 |
| 2 Mbps | 30.266 | 842 | 27.820 | 37,542,832 | 9.9234 | 44,587.7 |
| 1 Mbps | 30.191 | 855 | 28.320 | 38,662,251 | 10.2447 | 45,219.0 |

三档采样窗中，Viewer 关键帧请求和 Host 队列丢帧触发均为 0。Intel Quick Sync MFT 原位改码率返回 `S_FALSE`，重建后 CBR 的平均码率读回对应目标。4→2 Mbps 的实际平均码率仅差 0.58%，每帧字节基本相同；进一步降低至 1 Mbps 也没有减少输出。当前样本在稳定直连仍约 10 Mbps，超过现场报告的 3 Mbps Relay 带宽。本轮不满足开始原热点 QUIC 测试的条件。原始 Host 计数见 `build/real-cross-nat-acceptance/host-usb-direct-4to2.log`。

#### 同一 USB 直连下的软件 H.264 4→2 Mbps 对照

使用临时 Host 构建强制选择 Microsoft software H264 MFT，保留实际 DXGI 桌面捕获、同一 DISPLAY2 循环画面、2560×1440 输出和同一平板 USB TCP/TLS 直连。Host 两秒计数取连续完整窗口，排除开始或切换后的前 8 秒。

| FPS 上限 | 目标 | 秒 | 帧数 | 实际 FPS | 编码字节 | 实际 Mbps |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 30 | 4 Mbps | 30.582 | 451 | 14.747 | 23,152,752 | 6.0566 |
| 30 | 2 Mbps | 30.512 | 448 | 14.683 | 23,232,970 | 6.0915 |
| 10 | 4 Mbps | 30.553 | 300 | 9.819 | 15,671,797 | 4.1035 |
| 10 | 2 Mbps | 30.572 | 300 | 9.813 | 15,443,152 | 4.0411 |

30 FPS 上限下原位更新返回 S_OK，CodecAPI 均值读回 2 Mbps，输出媒体类型保留会话初始的 6 Mbps。10 FPS 上限复核时两档分别重建，CodecAPI CBR 均值和输出媒体类型都与目标匹配，实际均编码 300 帧。4→2 Mbps 仅减少 228,645 字节（1.46%），两档均无发送队列触发或 Viewer 关键帧请求。此对照证明 Microsoft 软件 MFT 在该输入上也能复现输出没有随目标明显下降的现象，未确定 Intel 内部控码的具体限制。根据验收门槛未开始热点 QUIC。Host 日志见 `build/real-cross-nat-acceptance/host-usb-software-4to2.log`。

#### 软硬 H.264 宏块 QP 与 Media Foundation 输入时钟

同一平板 USB TCP/TLS 直连本机 Host，同一原始四秒循环画面，DISPLAY2，2560×1440、10 FPS 上限。两种编码器均进入 native `encoder_context::encode`。Host 传入约 102 ms 间隔的 PTS，native 给 Media Foundation 的样本时长固定为 100 ms。每档预热至少 8 秒。每档解析从关键帧开始的 56 帧（806,400 个 16×16 宏块）的 FFmpeg 软件解码 `-debug qp` 输出，另取独立的约 30 秒窗口汇总编码字节。

| 编码器 | 目标 | 宏块 QP 中位数 | QP 51 占比 | PTS 间隔中位数 | 秒 | 帧数 | 编码字节 | 实际 Mbps |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Intel Quick Sync | 4 Mbps | 49 | 26.7856% | 102.0045 ms | 30.643 | 300 | 15,224,370 | 3.9746 |
| Intel Quick Sync | 2 Mbps | 51 | 99.9990% | 102.2013 ms | 30.651 | 300 | 14,589,381 | 3.8079 |
| Microsoft 软件 MFT | 4 Mbps | 51 | 100% | 102.0115 ms | 30.537 | 300 | 15,990,808 | 4.1892 |
| Microsoft 软件 MFT | 2 Mbps | 51 | 100% | 101.6724 ms | 30.528 | 300 | 14,862,992 | 3.8949 |

四个短样本的输入 PTS 全部严格递增，输出帧 PTS 与对应输入一致。两种编码器四个档位的 CBR 平均值与输出媒体类型均读回目标。硬件目标降低后宏块 QP 从中位数 49 升至 51，说明码率目标确实改变了其量化。软件两档均在 QP 51。该结论适用于这段高复杂度画面与本轮测得的帧率。长窗口中硬件和软件输出分别只下降 4.17% 和 7.05%，均无 Viewer 关键帧请求或 Host 队列丢帧触发，2 Mbps 档仍输出约 3.8–3.9 Mbps。根据验收门槛未启动热点 QUIC。

证据位于 `build/real-cross-nat-acceptance/` 内的 `host-usb-mbqp-*.log`、`host-usb-mbqp-*-summary.json`、`host-usb-mbqp-histograms.jsonl` 和四份 `qp-*.csv`。保留统计和时间戳，完成分析后清理桌面原始码流。

#### 2 Mbps 下 1440p 与 1080p 实机对照

本机 Intel Quick Sync、同一原始四秒画面、同一平板 USB TCP/TLS 直连。固定 H.264、2 Mbps 目标与 10 FPS 上限，仅切换编码分辨率。平板 MediaCodec 确认输出分别为 2560×1440 和 1920×1080。排除启动或切换后前 8 秒，各统计 15 个完整约 2 秒窗口。

| 输出 | 秒 | 帧数 | 实际 FPS | 编码字节 | 实际平均 Mbps | 两秒最高 Mbps | 达到或超过 3 Mbps 的窗口 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 2560×1440 | 30.667 | 300 | 9.783 | 14,251,868 | 3.7178 | 4.1803 | 15/15 |
| 1920×1080 | 30.714 | 300 | 9.768 | 7,446,345 | 1.9395 | 2.1832 | 0/15 |

1080p 编码字节下降 47.75%。拆除 USB 转发并切换自动连接后，平板的 Wi-Fi 实际位于与 Host 相同的局域网，本次记录仅用于局域网验收。该会话中 Viewer 记录 `DirectQuic` 首帧，约 60 秒稳态窗口输出 576 帧（约 9.6 FPS），没有观察到 Relay 回退。原手机热点跨网验收需要平板接回该热点。证据为 `build/real-cross-nat-acceptance/host-usb-resolution-ab-summary.json`、`host-usb-resolution-ab.log`、`tablet-lan-quic-1080p.log` 和 `host-lan-quic-1080p.log`。

用户将本轮范围调整为局域网后，在同一个已经出画的 1080p DirectQuic 会话再次播放原循环。略去画面启动前 8 秒，Host 61.930 秒编码 588 帧、14,689,408 字节，平均 1.8975 Mbps、约 2 秒窗口最高 2.1418 Mbps，未记录传输回退或会话结束。重叠的平板 60.022 秒计数窗口新增输出 550 帧（约 9.2 FPS），解码器恢复数保持为 0。保留 1080p、目标 2 Mbps、10 FPS 上限和自动连接模式，结束时停止本机循环画面。

#### 局域网 QUIC 1080p 帧率阶梯

在同一本机 Intel Quick Sync 与平板的已建立 DirectQuic 会话上，自动连接，原四秒循环画面，1920×1080，目标 2 Mbps。从此前 10 FPS 基线依次调到 15、24、30 FPS。各档排除设置确认后前 8 秒，取至少 30 秒的完整 Host 统计窗口。平板解码日志确认三档都是 1920×1080。

| FPS 上限 | 秒 | 编码帧数 | 实际编码 FPS | 编码字节 | 平均 Mbps | 两秒最高 Mbps | 达到或超过 3 Mbps |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 15 | 30.364 | 440 | 14.491 | 7,414,280 | 1.9534 | 2.1615 | 0/15 |
| 24 | 30.386 | 690 | 22.708 | 7,852,843 | 2.0675 | 2.3948 | 0/15 |
| 30 | 30.322 | 838 | 27.637 | 9,290,656 | 2.4512 | 2.8490 | 0/15 |

Host 保持同一会话和 2 Mbps 编码目标，观测窗口内未记录视频回退，平板持续出画且未记录解码器恢复。本轮最高通过的上限为 30 FPS，实测约 27.6 FPS。测试后关闭循环画面，保留 1080p、2 Mbps 和 30 FPS 上限。详细数值、Host 与平板日志位于 `build/real-cross-nat-acceptance/` 的 `host-lan-quic-fps-sweep-summary.json`、`host-lan-quic-fps-sweep.log`、`tablet-lan-quic-fps-sweep.log`。

### Android 原画和软键盘验收

2026-12-05，在 Samsung SM-X510（Android 16，API 36）覆盖安装 ARM64 测试包，保留已保存的设备和凭据。原画连接在同一局域网通过 Direct TCP/TLS 收到 2560×1440 的 DeflateBgra 帧并呈现。对 Android 截屏中的四个纯色测试区域采样，像素 RGB 值分别精确匹配源值 (225,35,75)、(37,209,73)、(31,89,231) 和 (203,161,41)。退出后确认原画选项已保存，切回标准模式重连，通过 DirectQuic 收到并呈现 H.264 首帧。

横屏 2304×1440 下在手动连接页聚焦密码输入，实际软键盘从屏幕 y=711 开始。密码框底边 y=459，「连接桌面」按钮底边 y=657，均在键盘顶部之上。验证未提交测试密码。Android 运行时契约测试通过，Android ARM64 与 Windows 媒体项目构建成功。

### Android 原画与标准模式局域网动态对照

在同一 Host 预览包 `0.4.2-preview.20261205-212438.g0eb5fdc`、同一 Samsung SM-X510、同一 2560×1440 原循环画面和仅直连路径上对照。标准模式用平板当时保存的 30 FPS、30 Mbps H.264 设置。原画为全尺寸 DeflateBgra、直连 TCP/TLS。先前用不同 Host 构建的标准档不纳入本次匹配数据。

| 模式 | 平板应用呈现计数 | 收到的完整视频负载 | Host→平板网卡平均 | 卡顿和连接 |
| --- | --- | --- | --- | --- |
| 标准 | 40.007 秒 412 帧，10.30 FPS | 同窗口 11.28 Mbps | 40 秒 15.07 Mbps | Surface 视频层帧间隔 P95 365 ms、最长 5.05 秒。QUIC 两次切回直连 TCP，中间恢复一次 QUIC，原会话未重新连接 |
| 原画 | 可连续计量的 9.999 秒 8 帧，0.80 FPS | 同窗口 21.24 Mbps | 40 秒 10.00 Mbps，最高连续 10 秒 22.46 Mbps | 完整动态窗口约 47 秒内多次自动重连，部分重连未收到首帧。无法给出整段稳态帧率 |

网卡字节计数包含 Host 发往平板的传输开销和部分未完整到达应用的帧，原画 40 秒内有 15 秒低于 1 Mbps，整段平均受断流影响。应用侧视频负载只统计收到的完整视频帧。证据位于 `build/real-cross-nat-acceptance/` 的 `tablet-lan-picture-comparison-summary.json`、`host-lan-picture-link-summary.jsonl` 和两端模式日志。

### RGB 无损 TCP 写入进展与局域网复测

旧版原画局域网日志里，多轮 `media-send` 在 DXGI 开始采集约 2.0–2.2 秒后以 `OperationCanceledException` 结束，有的 `video_tx=0`。平板完成接收的窗口里，收帧数与呈现数相等，解压加 Surface 提交的采样均值约 54–62 ms。旧路径为整帧统一两秒写入期限。修复为 RDM2 同一帧内分块写入，两秒无进展和 20 秒总上限。普通桌面 RGB 生产者在已有一个帧排队时暂缓压缩。

以同一 Samsung SM-X510、局域网仅直连、原 2560×1440 循环画面验证。会话维持 DirectTcp，66–67 秒稳定采集期无发送超时、回退或重连，日志中有 6 帧超过旧两秒期限仍完整写出，最慢完成时间 2,742 ms。平板在 60.010 秒新增绘制 28 个源帧，约 0.47 FPS，共 97,526,312 字节，应用视频负载 13.00 Mbps。平板解压和 Surface 提交的窗口均值为 56.8–138.1 ms。匹配区间本机至平板网卡平均 13.84 Mbps。完整无损帧仍约 3.3 MB，传输仍限制实际帧率。本次证明慢帧可以继续送达，未验证流畅的 1440p 无损动态画面。Android 契约新增分块保持 RDM2 字节、持续进展、无进展超时与单帧总期限检查，均通过。

证据位于 `build/real-cross-nat-acceptance/` 内的 `host-lan-rgb-progress-summary.json`、`host-lan-rgb-progress.log` 和 `tablet-lan-rgb-progress-original.log`。

### Android 原画分块复用局域网复测

同一 Samsung SM-X510 和原 2560×1440 循环，DirectTcp。预热后观测 66.94 秒，平板在 60.023 秒新增提交 44 个源帧，实际 0.73 FPS。完整视频负载 83,809,484 字节，平均 1.82 MiB/帧、11.17 Mbps。基线 0.47 FPS、3.32 MiB/帧、13.00 Mbps。网卡至平板 66 秒平均 11.62 Mbps，基线 13.84 Mbps。

复测无回退、重连或发送超时，Host 完整发送超过两秒的帧从 6 个降为 2 个，最长一次 3.50 秒。平板采样到的最长 Surface 出画间隔为 3.57 秒，动态画面仍可见停顿。解压加 Surface 提交的窗口均值为 43.2–78.6 ms。初版分块试跑曾出现 9.86 MB 的负载和 6.54 秒的发送，最终版本在候选分块可用时选择两种编码中较小的结果。

平板报告 `DeflateBgraTiles 2560x1440`，四个测试色块的截图 RGB 值均匹配源值。Android 契约另检查含边缘块的完整 BGRA 往返、唯一块退回旧路径以及无效引用。复测证据在 `build/real-cross-nat-acceptance/` 的 `host-lan-rgb-tiles-best-summary.json`、两端 `rgb-tiles-best` 日志和 `tablet-lan-rgb-tiles-best-pixels.json`。

### Android 原画上一帧滚动复用

同一 Samsung SM-X510、原 2560×1440 循环、局域网 DirectTcp，两轮稳态均约 67 秒。最终 Host 编码器先统计完全匹配的块，覆盖不足四分之一时跳过差分压缩。采集计数和 TCP 写入日志表明，两轮稳态都发送了 0 张差分。最终轮预热阶段成功发出 3 张差分（3,695、80,674、24,659 字节），表明协议可用。原循环使用连续小数位移，稳态未找到足够多逐字节一致的块。

| 测量 | 帧内分块基线 | 差分初次试跑 | 低开销差分复测 |
| --- | ---: | ---: | ---: |
| 平板实际出画 FPS | 0.73 | 1.10 | 2.12 |
| 完整视频负载 MiB/帧 | 1.82 | 1.61 | 1.72 |
| 应用视频负载 Mbps | 11.17 | 14.83 | 30.44 |
| Host 至平板网卡 Mbps | 11.62 | 14.29 | 29.40 |
| 采样到的最长 Surface 出画间隔 | 3.57 秒 | 1.55 秒 | 1.78 秒 |

最终轮应用侧计数为 60.024 秒内新增提交 127 帧、228,390,245 字节。网卡计数覆盖 66 秒，应用与网卡口径使用不同时间窗。两轮稳态都无回退、重连或发送超时。较高帧率伴随较高吞吐，稳态帧仍用独立编码，不能将变化归因于差分。像素契约用 17×11 非整块位移模拟滚动，经 TCP 帧封装逐字节还原 BGRA，并验证参考序号失配。

证据位于 `build/real-cross-nat-acceptance/` 的 `host-lan-rgb-delta-summary.json`、`host-lan-rgb-delta-final-summary.json` 与对应两端日志。


## Windows 双机 H.265 与 H.264 回退

2026-12-11，使用两台 Windows 机器，在已核对指纹的 TCP/TLS 局域网会话中测试真实桌面（2560×1440）。Host 运行本轮构建，Viewer 验收探针使用 `SessionClient` 和 D3D11 解码器，读取并硬解码实际视频关键帧。

| 场景 | 观测 |
| --- | --- |
| Host 能硬编、Viewer 能硬解 | 协商 `hevc`，收到并硬解码 H.265 首个关键帧。Host 报告硬件编码。 |
| Viewer 省略 HEVC 能力 | 协商列表为 `h264,deflate`，收到并硬解码 H.264 首个关键帧。 |
| 已用 HEVC 的会话中注入解码初始化失败 | 用不支持的 4098 像素宽度触发 `0x80070057`，探针通过原控制通道发送与 Viewer 相同的 HEVC 回退请求。320.1 ms 后已接收并硬解码 H.264 关键帧，视频序号从 1 延续到 2，原 TLS 控制连接上的 ping/pong 成功。Host 日志记录 `hevc_disabled fallback=h264`。 |

320.1 ms 为这一次从发出回退请求到硬解码成功的时间。该探针检查双机协议和媒体切换。

同日使用正式 WPF Viewer 的认证、接收、解码和 D3D11 呈现路径复测。在独立验收构建中添加故障注入和观察点，回退逻辑沿用正式代码。两轮均先呈现 HEVC 第 1 帧，随后用普通刷新请求触发下一次编解码。

| 注入位置 | 双机结果 |
| --- | --- |
| Viewer 的 HEVC 解码路径 | 第 2 帧触发原生解码器初始化错误。Viewer 的生产异常处理自动上报，D3D11 呈现 H.264 第 3 帧关键帧，原 TLS 连接返回心跳。两次呈现相隔 428.6 ms。 |
| Host 的 HEVC 编码提交路径 | 在刷新帧编码前注入 HRESULT `0x80004005`。Host 自动重建 H.264 编码器，Viewer 硬解并呈现 H.264 第 2 帧关键帧，原 TLS 连接返回心跳。两次呈现相隔 485.0 ms。 |

两轮的会话标识均在各自的编码切换前后保持一致。上述间隔按单次现场观测记录，起点是首张 HEVC 帧呈现，与探针的计时口径不同。


### Android 真机固定 LAN 接入

2026-12-11，在 Samsung Galaxy Tab S9 FE（SM-X510，Android 16）上通过 Wi‑Fi 连接 `192.168.1.3:48200`。两轮使用同一个保存的 LAN 地址，由 Host 本机授权。未另建测试监听端口，应用按正常流程协商直连 QUIC。

| 场景 | 实测结果 |
| --- | --- |
| 正式 Android APK | 收到 1920×1080 的 HEVC 关键帧，`c2.exynos.hevc.decoder` 在低延迟模式下呈现首帧。 |
| Android 解码初始化故障 | 独立验收 APK 先呈现 HEVC 第 1 帧，在第 5 帧解码配置处注入无效宽度。生产异常处理自动报告故障，`c2.exynos.h264.decoder` 在 **451.6 ms** 后呈现 H.264 第 6 帧关键帧。切换前后会话标识一致，原控制通道继续收到心跳。 |

451.6 ms 从 Viewer 报告解码故障起算，到 H.264 硬解画面提交为止。故障注入和观察代码仅在验收 APK 中。
