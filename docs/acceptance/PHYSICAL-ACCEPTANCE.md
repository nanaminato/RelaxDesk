# 端到端验收

| 验收项 | 结果 |
| --- | --- |
| Windows 局域网直连，核对指纹、批准、显示真实桌面、键鼠操作和主动断开 | 通过 |
| Windows 双机，Host 向 Viewer 复制文本、Viewer 向 Host 发送文件、播放系统声音 | 通过 |
| Windows 双机，H.265 首帧、缺少 HEVC 能力时使用 H.264、编解码故障后同会话回退 | 通过 |
| Android 局域网直连、标准画面与 RGB 原画切换、纯色像素校验 | 通过 |
| Android 解码故障后同会话回退 H.264，Wi-Fi 断开后重连并恢复 QUIC 视频 | 通过 |
| 设备 ID 经 Relay 跨网连接并控制桌面 | 通过 |
| 跨网时稳定建立并保持 P2P 直连 | 未通过 |

## 未测试

- 两端均为 Windows Home 的完整流程，包括首次拒绝、撤销、重连、输入释放与停止共享。专项结果只覆盖表中操作。
- 双向文件及图片剪贴板、混合 DPI 多屏、HDR、窗口跟随、同尺寸画质切换、帧率与软件编码负载、会话超时。各项按下表复测。
- 安装升级、服务维护与真实 SCM、跨账户授权、锁屏、登录和重启。UAC 画面和输入[分别验收](UAC-DESKTOP-VALIDATION.md)。
- 显卡设备丢失、Android 长时运行和温升、不同解码器、移动网络切换、持续 60 FPS、1440p 无损动态画面流畅度与物理输入到显示延迟。
- Android x86_64 安装包运行、API 35 模拟器、网络迁移前后触摸与键盘释放、扬声器实际输出。Windows Viewer 需单独复测同样的跨网场景。
- IPv4、IPv6、双栈和网卡切换，地址重新分配后的候选发现、目录离线、普通与双重 NAT、CGNAT、严格 NAT、禁 UDP、Tailscale 直连和 DERP。补测跨国高延迟、丢包、热点动态降码率及恢复，检查编码器实际输出码率是否随之下降。见[网络矩阵](../design/ADAPTIVE-CONNECTIVITY.md#9-实施顺序与验收)。

## 复测准备

请在空闲测试设备上按本页复测。准备本机操作者，使用测试文件和空白编辑器，出现卡键或失控时可从 Host 停止共享。

先按[专项验收索引](../README.md#验收)选择场景。每项只写通过或未通过，未执行或缺少必要证据的部分单列。性能测试按[基准计划](../BENCHMARKS.md)执行。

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

## 宿主机分辨率与断开恢复

从仓库根目录运行以下测试。前两项使用模拟屏幕，最后一项只读当前显示器信息。

```powershell
dotnet build src/RelaxDesk.Host -c Release --artifacts-path build/host-resolution
dotnet build src/RelaxDesk.Smoke -c Release --artifacts-path build/host-resolution
$smoke = 'build/host-resolution/bin/RelaxDesk.Smoke/release/RelaxDesk.Smoke.exe'
$hostExe = (Resolve-Path 'build/host-resolution/bin/RelaxDesk.Host/release/RelaxDesk.Host.exe').Path
& $smoke --host-resolution-contracts
& $smoke --host-resolution-tls $hostExe
& $smoke --host-resolution-probe
```

经本地使用者确认并准备好手动恢复后，在单屏、未锁定的物理控制台运行 `& $smoke --host-resolution-probe --apply-and-restore`。它会短暂切换到较小的同宽高比模式，约 1.2 秒后恢复。窗口可能移动，现有连接可能中断。

单屏实测通过 2560×1440 → 2048×1152 → 2560×1440，恢复后读回布局一致。另一次回环 TLS 测试在模拟屏幕上验证了新画面解码及断开恢复。以下双机和多屏测试仍需实机验收。

1. Windows 和 Android 分别连接物理 Host。取消确认应无变化，确认后检查画面、鼠标或触控坐标。连续切换两次，分别验证手动恢复、主动断开和网络中断后恢复首次修改前的尺寸。
2. 混合 DPI、HDR 和负坐标副屏分别测试全桌面与单屏授权，检查未选屏幕的尺寸、布局与输入映射。记录驱动对刷新率和 HDR 的实际处理。
3. 切换后拔出目标屏、换接另一块屏或在本地另改尺寸，断开时应保留其他设备与本地改动。确认恢复失败时 Host 提示和日志可见。

## MSTSC 对齐双机复测

使用同次构建的 Windows x64 Host 和 Viewer 角色 ZIP。将 ZIP 和对应 `.sha256` 文件复制到测试机，解包前用 `Get-FileHash -Algorithm SHA256 -LiteralPath <ZIP>` 校验。Host 从本地窗口启动共享并批准首次连接，Viewer 从设备库连接。每轮保存解包版本、传输模式、实际编码和解码路径及帧尺寸。

本机用 `scripts/verify-role-packages.ps1` 验证解包产物时，将角色包中的 `RelaxDesk.Native.dll` 放在 `-SmokeApplication` 的程序目录，供 H.264 解码和 QUIC 测试使用。启用 `-VerifyAdaptiveIce` 时还需提供用 `-p:RelaxDeskIceTests=true` 构建的 `-TestsApplication`，并将同一份 DLL 放在 Tests 程序目录。验收在运行媒体和连接用例前核对 Tests 目录中的 DLL SHA-256。

| 验收项 | 操作和证据 |
| --- | --- |
| 4:4:4 清晰度和耗时 | 在测试文档滚动场景按 [弱网指南](../benchmarks/WEAK-NETWORK-TESTING.md) 复测 4:2:0 与 4:4:4。用 [远程位图采样](../benchmarks/BENCHMARK-COLLECTION.md#remote-bitmap-collection) 或 Viewer 诊断 ZIP 记录解码样本数、P50/P95、提交速率和实际尺寸。用 ZIP 中的 `presentedVideo` 核对采样时的实际媒体路径，另记链路速率 |
| RGB 像素无损 | 用同一篇文档分别在不限速和 60 Mbit/s 视频下行滚动。用远程位图采样 `rgb-full` 和 `rgb` 记录实际尺寸、编解码 P50/P95、位图提交速率、视频流量及三种 RGB 帧数。另在正常会话选择 100% 缩放核对文字，手动刷新后确认继续呈现。[远程位图采样](../benchmarks/BENCHMARK-COLLECTION.md#remote-bitmap-collection) |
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

### MSTSC 输入到发光采样

在已配置 RDP Host 的 Windows Pro 或 Server 上，分别通过 RelaxDesk 和 MSTSC 连接同一台 Host，在各自的目标桌面运行同一个靶面程序。保持 Viewer 机器、链路、显示器刷新率、缩放和靶面在屏幕上的位置一致，记录两种会话的实际分辨率及已知编码路径。使用含本靶面入口的 Release Viewer 运行 `RelaxDesk.Viewer.exe --input-latency-target`。源码构建可用 `dotnet run --project src/RelaxDesk.Viewer -c Release -- --input-latency-target`。

初始靶面为黑色。F8 或靶面内鼠标左键按下会把它切为白色并增加响应计数。F7 重置为黑色，等 Viewer 上再次看到黑色后再触发下一次。键盘和鼠标各用独立的记录文件，两种连接采用相同输入设备及同样的尝试数，每种至少尝试 30 次并记录超时。可交替运行两种连接，再按各自的顺序为试次编号。

用同一台高速相机在同一画面记录输入开关的同步触发光与 Viewer 屏幕上固定区域。`trigger_frame` 是触发光首次出现的原始帧，`response_frame` 是该区域首次出现白色响应的原始帧。固定相机、曝光和所选区域，保留源素材。使用实际恒定采集帧率，勿用慢动作播放帧率或插帧后的素材。超过统一等待时限仍无可辨识响应时，保留试次并将 `response_frame` 留空。[高速相机与触发光测量方法](https://sid.onlinelibrary.wiley.com/doi/full/10.1002/jsid.1104)

CSV 列为 `mode,trial,trigger_frame,response_frame`。`mode` 填 `relaxdesk` 或 `mstsc`，各模式的 `trial` 按触发尝试从 1 开始连续编号，包含靶面未响应的试次。以下命令以实际恒定采集速率为 240 FPS、等待时限为 1000 ms 的录像为例。

```powershell
python scripts/summarize-input-latency.py path/to/annotations.csv --fps 240 --timeout-ms 1000
```

汇总使用两帧编号之差和采集帧间隔，分别报告响应 P50、最近秩 P95、成功样本数及超时数。P50/P95 只用于已看到响应的试次，结果应连同超时数和相机采样间隔解读。靶面测量的是单次输入反馈，连续滚动、文字清晰度和办公工作负载仍按各自的基准记录。

## 自适应选路

按 `correlation_id` 关联 `first-frame` 与 `adaptive_path`。`attempt_ms` 包括审批等待，`after_connect_ms` 从协商完成开始。分别核对控制、视频、文件和音频路径，模拟网络变化和实际网卡切换分开判断。ICE 提名成功后还要确认画面已从新路径呈现。
