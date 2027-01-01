# Avalonia 桌面连接端三阶段迁移计划

**当前只执行阶段一，目标为 Windows x64。** PR #34 仅维护设计。Codex 开工时从最新 main 新建独立实现分支（建议 feature/avalonia-viewer-windows），记录基线 SHA，另开 Windows 实现 PR。不要在本设计分支提交产品代码。完成 Windows 对照并给出结论后停止，后两阶段分别立项。

设计基线为 main 的 51770b14f754c60065a9f37579d1a00b5bfa2cca。本文给出后续实现任务，新端各平台能力与性能均待验证。实施前对比最新 main，优先采用已经合入的修复。

| 阶段 | 范围 | 进入下一阶段的条件 |
| --- | --- | --- |
| 1 · 当前 | 提取共用代码，实现 Windows Avalonia，与 WPF 同机对照 | 1A–1C 功能、性能、稳定性全部通过后才标记 WPF 已废弃。暂不切换默认入口 |
| 2 · 待阶段一通过 | Avalonia 成为桌面主实现，完善 Linux 设计、实现和实测 | Linux 提交实测结果和已知限制，Windows 主入口无回归 |
| 3 · 后续 | 完善 macOS 设计与实现 | 无 Mac，本阶段不测试，明确标记未验证 |

全程保留原 WPF 源码和可用回退路径，Android 继续使用原生客户端、MediaCodec 和 SurfaceView。保持 Host、Relay、线协议、默认编码及弱网策略不变。各平台状态独立记录，禁止以其他平台结果代替。

## 阶段一 · Windows 实现与 WPF 对照

### 1A · 固定原始 WPF，抽离共用实现

先保存 A 的 win-x64 Release 包、原生 DLL、运行时、配置、提交号与哈希，用每轮 A 的数据检查基线波动。把行为测试、共享逻辑提取和 UI 接入分成可独立回退的提交。抽离期间 WPF 保持可启动。

**会话所有权**

1. 从 src/RelaxDesk.Viewer/Connection 的 ViewerWindow.SessionSetup.cs、ViewerWindow.MediaReceiver.cs、ViewerWindow.ControlLoop.cs 及 ViewerWindow.Startup.cs 追踪私有嵌套的 ConnectionAttemptRunner。先固定授权拒绝、取消、重连、抢占、切屏、旧回调和断开的行为。逐步移出 RunAsync、BuildSessionClient、控制及媒体循环对 ViewerWindow 实例的依赖，保留单次连接尝试对连接、取消源、子任务及清理的所有权。
2. 直接使用 Core 的 SessionClient、ConnectionRecovery、AutoFallbackVideoChannel、DisplayViewerSession 和现有画质策略。沿用 KeyFrameRecovery、VideoStallRecovery、乱序等待、冗余保护和恢复节流。每个会话保留一个媒体接收者、一套恢复决策。UI 负责交互和低频状态，禁止复制整份 ViewerWindow 或另写选路、重连、画质状态机。
3. 用明确的配置快照、目标状态和少量回调替换窗口字段访问。凭据及指纹确认由 UI 异步返回，取消后忽略旧结果。对话框、焦点、布局和低频统计由各宿主调度。发送顺序、序号分配、恢复和呈现反馈沿用原串行化边界。不得用大量同名接口属性复刻 ViewerWindow。
4. 真正通用的策略留在 Core，Win32 和原生媒体实现放 RelaxDesk.Windows。Viewer 专用编排若无法自然放入现有程序集，可增加一个无 UI 的 Viewer.Shared，说明原因并检查 Host 依赖及发布体积。不要引用 WPF 可执行项目或把整份 ViewerPreferences 和 WPF 类型带入公共层。先用现有公开 API，按需调整内部可见性。

**Windows 视频热路径**

- 两端共用一份收帧、校验、解码、呈现及恢复循环。直接使用 MediaDecoder、DecodedSurface、GpuVideoFrame、D3D11Renderer，保留现有 CPU 回退。只对宿主交付子 HWND、物理尺寸、可见状态与视口变化的部分做适配。暂不引入通用 GPU 接口、SDL、额外表面池或插件体系。
- 沿用 MediaReceiver 的 retained、retainedSubmitted、重绘信号、Busy 有界重试、延迟提交、设备恢复和重连快照。窗口变化时重画保留表面，不重复报告首帧。参考现有释放顺序，按解码表面池约束归还旧帧。不得默认新增帧队列、渲染线程或逐帧 Dispatcher 调用。
- 复用 DisplayGpuOutput、DisplayGpuTarget 和 SharedGpuDisplayMetrics，按需仅传垂直同步、缩放等必要配置。附加窗口沿用 Closing → 渲染线程 Remove → post(Closed) 确认，主窗口检查等价顺序。避免重复创建资源管理器。
- 区分 DisplayViewerSession.Presented(generation) 的就绪门控和 ControlLoop 的 Presented / ReportVideoPresentation 逐帧反馈。主目标首次成功提交有效新帧时按原时序更新 _lastPresentation、连接反馈、诊断与首帧统计。Busy 后重试成功只记一次。已提交帧重绘、额外显示器重复输出、失败及过期帧不增加反馈。热路径不等待 UI 调度。

**原生输入边界**

从 Rendering/NativeVideoHost.cs 提取子窗口创建与销毁、Win32 消息翻译、扫描码、修饰键、鼠标捕获、拖放、IME 上下文与光标状态。WPF 保留 HwndHost、ComponentDispatcher.ThreadFilterMessage 和框架焦点处理。宿主各自负责注册与解绑消息入口。每条输入事件只有一个转发方，子窗口已有焦点时不要把焦点抢回父窗口。仅对子 HWND 关联或恢复 IME。失焦、捕获丢失、断开均释放按键，销毁前恢复光标、IME 并解除挂钩。

**1A 出口**　原 WPF 走共享实现 B，提交 B−A 对照，确认协议、输入事件序列、反馈次数、Host 与 Android 无回归。发现共享提取导致退化先修复，不能靠 C 与 B 相近掩盖。保留可复跑的 A、B 产物。

### 1B · 最小 Avalonia 实机会话

在 src/RelaxDesk.Viewer.Desktop 使用仓库稳定 .NET 11、net11.0-windows、x64 和稳定 Avalonia。保持独立启动、包名及配置，不改变默认入口、安装关联或已有凭据。

做到真实 LAN 会话可用。地址输入、完整指纹核对、登录、批准或 TOTP、取消、H.264 硬解首帧、独立光标、键鼠、全屏、切屏与断开均可操作。首次仅在内存保留凭据，禁止静默信任或记录敏感数据。

- 对照 RelaxDesk.Viewer/Rendering/NativeVideoHost.cs。WPF 保留 HwndHost，Avalonia 使用 NativeControlHost，在创建回调中将父 HWND 交给现有 GraphicsDiagnostics.CreateChildWindow，返回子 HWND 的平台句柄。两个宿主共享子窗口创建、消息处理和清理逻辑。WPF 的 WndProc 不会自动迁移，Avalonia 必须显式接入子窗口消息，销毁前解除挂钩，定义唯一销毁方。按物理像素同步尺寸、DPI、焦点及可见性。
- 直接调用 RelaxDesk.Windows/Media 下 MediaDecoder.DecodeSurface → DecodedSurface → D3D11Renderer(surface.Surface, childHwnd)。按兼容设备和目标复用渲染器，沿用 DisplayGpuOutput 的多目标管理。保留 NativePointerDecoder 对元数据的顺序处理及系统光标路径。复用 Win32 扫描码、捕获与焦点丢失处理，避免 Avalonia 与 Win32 重复发送。验证形状、热点和静态画面移动。
- 普通工具栏与视频分区。全屏先测独立 Popup 的遮挡、焦点、快捷键和多屏定位，必要时用独立工具窗。显示重连遮罩前隐藏或解绑视频目标，复用已有快照。菜单开合不得反复重建交换链或改变远端分辨率。

**帧身份与资源归还**

1. 验证 DecodeGpu 的输出是否对应本次输入。同步契约成立则原样复用。仅在确认延迟输出时关联原连接、解码与显示代次、帧序号、元数据和接收时刻，禁止按最近一次输入猜测。
2. 沿用现有接收路径，在解码前按 DisplayViewerSession.AcceptFrame 校验。输出时再次核对连接、解码实例、目标和显示代次，沿用现有 Ready 输入门控。仅当前有效目标成功提交后调用 Presented(generation)。Busy、隐藏、过期或只完成解码均不确认。目标重建后即使显示代次未变，也须验证当前目标可交互。提交时间不等于发光时间。
3. 保持压缩参考链，待显示结果只保留最新有效帧，分别统计硬解内部和 GPU 在途资源。覆盖、失败和取消均由唯一所有者回收。异步回调失效后仍要释放其资源。最小化限制积压，恢复时重画或走既有关键帧恢复。
4. 窗口解绑先撤销目标、阻止新提交，在渲染所属线程停止对旧句柄的访问并确认解绑，再由 UI 宿主销毁一次。关闭前主动发起解绑，意外销毁也要使旧任务失效，防止句柄复用。GPU 在途资源依后端完成信号归还。禁止 UI 与渲染线程相互同步等待。仅换窗口不关闭连接。会话结束时先释放按键和捕获，再取消并观察工作任务，排空回调、释放表面、设备与连接。

**按需呈现**

- 网络乱序由现有 Core 处理。按解码器能力限制在途提交，饱和时沿用现有过期与关键帧恢复策略。独立统计压缩队列、参考表面、GPU 在途和待显示结果。一个待显示结果的上限不适用于解码参考池。
- 新输出、曝光、尺寸或视口改变、目标恢复及有界 Busy 重试才触发视频绘制。合并重复通知，重绘沿用保留帧。系统光标、菜单和统计更新不驱动视频循环。合成光标需要重画时复用已有视频。禁止固定 60 Hz 轮询。
- 隐藏时停止无效呈现，继续消费必要的控制及媒体数据。仅在已有协议支持时降低上游工作量。区分本地隐藏与网络停帧，恢复后优先显示最新有效帧，参考链失效才按节流请求恢复。无后续帧时也须回收最后一批完成资源。

**1B 出口**　用最小客户端 C 跑 A/B/C 同机合成 Host 对照和 B/C 固定码流回放，先定位原生宿主、焦点、合成或调度开销。必要时用等价 GPU 表面单独测纯呈现。此时只能确认方案可行，不得废弃 WPF。

### 1C · 完整功能迁移与发布包复测

按 [Windows 使用指南](../guides/VIEWER-UI.md) 逐项记录已验证、降级、未支持与未测。首帧演示不能代替完整连接端交付。

- 主机列表、缩略图、历史、国际化、登录、信任撤销、无人值守接续、访客、Relay 列表与激活、仅设备 ID 连接、候选路径、自动重连与抢占。被接管后不能抢回
- 画质菜单和统计、多屏拓扑与独立窗口、原尺寸及缩放、快捷键、组合键、IME、系统音频、按权限启用的麦克风、剪贴板、文件及文件夹传输逐项对照
- 在 Windows x64 的干净环境验证安装、升级、卸载、原生依赖和第三方声明。沿用框架依赖发布策略，新包独立命名。原 WPF 与 Android 构建、安装及连接流程无回归
- 输入沿用现有坐标映射，验证黑边、负坐标、混合 DPI、切换显示器、Ctrl 多选、左右修饰键、滚轮和拖动。失焦或断线释放按键与鼠标。物理键与 IME 提交文本避免双发。系统保留组合键提供显式发送菜单。
- Opus/PCM 使用现有协商和缓冲策略。音频设备热插拔或麦克风权限拒绝不得中断视频。验证静音、音量、长时同步与重新连接。麦克风能力取决于 Host 和双方授权。
- 文本、HTML、图片、文件列表各自协商。在 Windows Shell 实测双向复制粘贴、取消、重名、目录、断流恢复及剪贴板回环。系统无法延迟提供文件时提供显式收发，标记功能差异。保留授权、路径校验和带宽调度，文件传输不得挤占交互。
- 复用系统安全凭据存储或对应平台服务，缺失时只在内存持有。测试指纹变化、撤销信任、拒绝批准、取消登录和重复打开同一主机。不同客户端不得并发覆盖配置。
- 对 win-x64 核对 ICE、QUIC、音频编解码和图形库。实际发送数据报和可靠流，不能仅凭库加载成功或 System.Net.Quic 可用判定。自动模式测试 UDP 遮断、TCP/WSS 兜底及恢复，强制模式按现有语义报告失败。记录控制、视频、文件实际路径。仅验收当前 main 已有的路径能力。

对照两端实际发送的输入事件序列，覆盖 Ctrl 连选、Shift、左右修饰键、多键拖出窗口、全屏菜单切换、失焦、IME、触控板和光标热点。检查主机列表、后台缩略图、统计窗口、工具栏动画、多会话、断开回到主页的额外负载。完整 C 必须执行 Final 和 Soak，不能沿用 1B 成绩。若共享代码变化，重新生成同提交 B 并复测 B−A。

### Windows 11 自动验收

以下为待实现的接口及工程判据，尚无实测成绩。目标是在有交互式桌面和可用 D3D11 硬解的普通 Windows 11 x64 电脑上，由 Codex 一次调用完成编排、异常复测、汇总和资格判断。默认不需要第二台电脑、外部摄像机、功率计或管理员级跟踪工具。

```powershell
./scripts/compare-windows-viewers.ps1 -BaselineViewer ./build/A/RelaxDesk.Viewer.exe -SharedWpfViewer ./build/B/RelaxDesk.Viewer.exe -AvaloniaViewer ./build/C/RelaxDesk.Viewer.Desktop.exe -Profile Final -OutputDirectory ./benchmarks/viewer-final
```

**复用现有工具**

- 仅新增薄编排入口。扩展 scripts/benchmark-renderers.ps1 允许独立指定 Viewer、固定 Host 和 Smoke。沿用 RelaxDesk.Benchmark.psm1、measure-resources.ps1 及 summarize-renderers.py。兼容 WpfSmoke 的 --render-smoke 及旧版 PASS WPF，同时修改驱动和脚本两处判断。B/C 返回结构化客户端类型、进程身份、场景、实际渲染路径及有效新帧计数，不能仅靠成功字符串或退出码通过。
- synthetic-loopback 使用一次性测试身份和独立配置，合成源与输入响应目标不采集 Viewer 自身，避免镜像递归。每轮只运行一个 Viewer，按 PID 和启动时刻分开采集 Host 与 Viewer。真实外部 Host 可用时再用 benchmark-office-motion.ps1 补测。
- 启动前记录三个包和原生库哈希、提交、运行时、GPU/驱动、显示器、刷新率、DPI、电源模式、实际编解码器及传输。统一 Release、预热、窗口尺寸、VSync、画质、码率与 GOP。逐个运行，超时后清理本轮子进程。锁屏、桌面不可用、环境不匹配记为无效，候选端独有的崩溃、硬解退化或卡死记为失败。禁止删去慢样本或降低画质换取通过。

| 档位 | 自动执行范围 |
| --- | --- |
| Quick | 日常冒烟，启动、硬解、首帧、输入、断开与释放，不授予废弃资格 |
| Standard | 1A 比 B−A，1B 增加 C−B、C−A。1080p60 H.264 硬解，静态、滚动、动态视频和输入，默认每场景预热后采样 60 秒 |
| Final | 1C 完整发布包重跑 Standard，加入完整 UI、弱网、功能、安全、安装回退、资源循环，自动运行 Soak 或引用同一候选哈希与匹配环境的有效结果 |
| Soak | 默认只对最终 C 连续运行两小时，异常时再对照 B 或 A。单独运行不授予资格 |

**三组对照与输入**

1. A 使用抽离前已封存的原始 WPF 包，不允许用 B 替代。B 与 C 来自同一提交。固定合成 Host 顺序运行，分别计算 B−A、C−B、C−A。共同指标包括有效新帧提交率、解码 P95、读回、CPU 和内存。三对各自过线，容差不能累加。A 缺少新埋点只免除明确限定为 B/C 的指标，不创建 A′。
2. B/C 视频性能主对照只需一次生成临时 1080p60 H.264 合成序列，保存压缩数据、相对时间、序号、代次、关键帧和光标元数据，校验同一哈希。停止 Host 编码后，按独立单调时钟的绝对期限从媒体读取边界顺序回放，经实际解码和原生 HWND 呈现。静态 30 秒、文字滚动及高动态各 60 秒，记录调度偏差，不按处理速度减负。无需通用播放器。回放通过不能覆盖同机集成回归，若仅合成 Host 场景变慢，检查 CPU/GPU 竞争、编码供帧和 UI 合成后再判断。
3. B/C 软件闭环用固定测试目标。参考 InputLatencyTarget，在 Viewer 实际输入入口记 T0，经控制通道驱动测试端改变带唯一序号的可见标记，识别对应解码画面，取该帧首次成功提交的 T1。两端点共用 Viewer 单调时钟，按序号回配，丢失和超时单列。每轮建议至少 100 次有效响应。禁止用下一帧或 RTT 替代。必要的小区域异步读取仅用于该场景，不允许整帧回读。报告名称为“软件输入到提交”，不声称测到屏幕发光。

### 自动判定规则

沿用 renderer、gpu_frames、cpu_frames、full_frame_readback_bytes、idle_repaints、gpu_busy、keyframe_requests 和 video_submit_latency。只计算主目标首次成功提交的新帧，按连接、代次、序号去重。收包数、解码数、Busy、保留帧重绘及附加窗口提交不得计入。按共同采样窗口汇总，预热单列。PipelineMetrics 每阶段仅保留最近 4096 个耗时样本，长测分窗并记录起止时间及样本量。不能用整场 FPS 对比最后一个窗口的分位数。若 A 仅提供全会话数据，三端另跑同口径固定预算对照，不能混用稳态值。measure-resources.ps1 补采 TotalProcessorTime 增量除以实际秒数（ms/s）及 PrivateMemorySize64，工作集单列。

| 必测指标 | 允许退化初值 |
| --- | --- |
| 动态场景有效提交 FPS | 下降 ≤ 1%，静态不考核 FPS |
| A/B/C 共同解码 P95，B/C 收帧至提交及提交间隔 P95 | 各增加 ≤ 1 ms |
| B/C 软件输入到提交 P95 | 增加 ≤ 5 ms，不能漏发、重复或丢失响应 |
| B/C 固定回放掉帧率 | 增加 ≤ 0.2 个百分点，按相同应呈现序列核算 |
| 进程 CPU 时间、稳态私有内存 | 每秒额外 CPU ≤ max(5 ms, 基准每秒 CPU 时间 × 10%)，私有内存增量 ≤ 30 MiB |
| 行为检查 | 常规硬解全帧回读、新增逐帧整图分配、无事件静态重复视频提交、关闭后未归还的会话资源均为 0 |

- 开跑前冻结场景、阈值和有效性条件。三端 ABC、BCA、CAB，双端交替起跑。逐场景逐指标算配对退化量，FPS 降低为正，其他增加为正。用同轮基准重复值检查噪声，极差超过容差视为不稳。三轮全部达标且基准稳定则通过。不同场景不得互相抵消。
- 仅波动或数值超界的场景追加 ACB、CBA、BAC，双端继续交替。六轮基准稳定且中位数与至少五轮达标才通过，基准稳定且中位数超标、至少四轮超标则失败。其他情况证据不足。保留全部轮次及排除理由。候选独有崩溃、卡死、硬解退化、资源泄漏、安全或功能失败直接 FAIL，不得以重测冲销。
- 可选项包括物理输入到发光、精确功耗、GPU 硬件时间和 PresentMon/ETW。能可靠归因视频交换链才报告系统显示数据。P99、GC 暂停、Dispatcher 延迟、显存及线程数用于诊断。缺可选数据不阻塞，不得以代理指标声称实际功耗或物理延迟相同。已发现的严重卡顿、泄漏或显示异常必须复查，未解释前不得放行。

### 单机弱网必须经过真实 Viewer

保留 QuicAdaptiveQualitySmoke 验证协议。它直接运行 SessionClient，不能替代 Viewer 验收。Final 默认对共享 WPF 与 Avalonia 做配对，发现异常或共享传输、反馈逻辑变化时补测原始 WPF 可比场景。无法排除共同回归时保留待确认。

- 复用 src/RelaxDesk.Smoke/Network 下的 MediaLink 逻辑、UdpLossRelay、NetworkImpairmentRelay.SharedBudget 和现有种子。只提取必要的测试夹具，在测试进程中接入实际 Viewer 的连接入口，使用正常控制循环、解码器、D3D11 Present 和 ReportVideoPresentation。禁止为测试改变生产选路、停帧恢复或画质算法。
- 沿用现有 Profile B（2 Mbit/s、60 ms、2%）和 Profile C（800 kbit/s、100 ms、5%），报告用 networkProfile 和 viewerVariant 分列。按正常、故障、恢复三段运行同一持续运动负载，另做一次 UDP 中断恢复和一次文件并发。带宽为媒体下行共享预算，延迟和丢包为 UDP 下行注入。TCP 备用通道核实共享限速。TCP 逐块等待仅属压力模拟。分别报告控制 RTT 与各通道实际覆盖，不能声称全链路具有相同 RTT 或丢包率。
- **先验故障，再判体验。** 测试夹具限定候选地址，记录每段起止、实际端点和路径变更。按链路核对转发字节增量、包数、主动丢包、排队溢出、实际延迟和预算等待。要求有足量媒体流经代理且注入期主动丢包非零，核对延迟和转发量符合配置及预设计时容差。低码率未触及预算时单独做饱和校验，不能仅凭吞吐低认定限速有效。切到备用链路及恢复后重新核对路径和对应代理计数。绕行、未生效或覆盖不可证记 INCONCLUSIVE / IMPAIRMENT_NOT_APPLIED，工具故障记 ERROR。已经确认的产品失败仍保留。
- **真实画面与控制。** 每段同时校验控制回显及有效新帧持续提交。动态源持续供帧时，最长冻结包含区间首尾无提交的等待。恢复时间从撤销故障到恢复路径首个有效提交，并检查后续持续推进。Profile C 自动模式沿用原测试的 TCP 备用和原控制连接上 QUIC 恢复要求，两条路径均须有实际成功呈现。控制失活、非预期断开、应恢复而未恢复、请求风暴或额外持续降档均阻塞通过。
- 弱网只用本段相对容差，正常网络 1 ms 标准不套用。相对同轮 WPF，建议有效 FPS 降幅 ≤5%，最长冻结、恢复时间、控制 RTT P95 增量各取基准的 10% 与对应绝对容差中的较大值作为上限，绝对容差依次为 100 ms、200 ms、10 ms。用相同的三轮及异常复测规则。保存分辨率、质量档位、实际码率、关键帧次数与文件进度，不能靠降低画质或饿死文件传输达标。

### 1C 出口与 WPF 废弃资格

以下检查与性能结果分别判定。复用 [基准指南](../BENCHMARKS.md)、[弱网恢复](WEAK-NETWORK-RECOVERY.md)、RelaxDesk.Tests 和 RelaxDesk.Smoke。Final 自动收集与当前产物对应的测试证据，不能从退出码成功推断未经检查的功能。

- **核心功能及安全**　按 1C 清单验证授权、指纹变化、信任撤销、抢占与重连、键鼠和 IME、缩放全屏、剪贴板、文件、音频、Relay、协议回退和安装回滚。检查真实输入序列、画面标记和传输结果。其他编码档次做协商、解码和失败回退回归，无需全量性能矩阵。多屏、外设等环境相关项优先用拓扑夹具或模拟事件并标注覆盖差异。关键行为无法自动确认时读取绑定版本的人工验收记录，没有证据则保持待确认。
- **证据分级**　本机必跑 H.264 硬解呈现、授权、输入、全屏缩放、文件剪贴板、弱网、断开重连及发布回退。多屏、混合 DPI、设备丢失和编码协商可用夹具，标注模拟范围。真实外网 NAT、特定显卡、HDR 屏幕、外设和其他系统实机作为补测。可选项未测不阻塞，已知关键回归不能标成可选缺失。
- **稳定性与低功耗行为**　C 执行 100 次切屏、最小化、断开重连与关闭循环，结合 Soak 检查 HWND、GDI/USER、交换链、D3D11 表面、原生计数、内存趋势及晚到回调。模拟 Busy、设备丢失、旧代次及同值句柄复用。对照空闲、静止、仅移动系统光标、滚动、最小化及恢复，确认无忙轮询、无隐藏后持续提交、无光标引起的重复解码。截图和重连快照读回单列。
- **回归与报告**　核对原 WPF 仍能独立构建、启动和回退，沿用 Host 和 Android 现有回归记录，按共享改动范围补测。输出原始日志、逐轮 CSV、Markdown 摘要和 JSON，列出版本哈希、环境、每项适用比较、阈值、差值、复测原因及证据路径。用固定样本测试比较器的通过、越界、缺值、错误版本、可选项缺失和复测分支。

- **证据绑定**　报告绑定 A/B/C、Host、原生依赖及脚本哈希、提交号、配置和阈值、测试样本、驱动及环境指纹。每次 Final 复核，包括复用的 Soak 和人工记录。仅文档变化且产物与测试条件一致可复用，失配或缺少必测依据时 evidenceValid=false，重跑受影响项目。给比较器增加负例，覆盖 A 被 B 替代、累计退化、代理绕行、只有收帧没有提交、过期报告、缺值和候选崩溃。

统一状态为 PASS、FAIL、INCONCLUSIVE、ERROR，退出码分别为 0、1、2、3。工具故障与产品失败分开记录。JSON 分列 performance、functionalParity、securityRegression、weakNetwork、stability、releaseRollback、evidenceValid、mandatoryMissing、optionalMissing 和 wpfDeprecationEligible。只有 Final 报告中 evidenceValid=true 且全部必测组 PASS、无必测缺失且无待查严重异常时，资格才为 true。其他档位即使成功也不授予资格。

脚本只报告资格，不自行修改仓库。通过后由 Codex 在 Windows 实现 PR 中用独立提交标记 WPF 已废弃并附报告，保留源码、构建、启动与回退说明。未通过或证据不足保持现状。阶段一不切换默认入口，提交结论后停止。

## 阶段二 · 切换桌面主实现，开发并测试 Linux

阶段一通过后，从已包含 Windows 成果的主线另开实现分支。先确认 Windows 核心功能和升级回退可用，再将默认桌面构建、安装、快捷方式、启动命令、更新和文档切至 Avalonia。验证全新安装、旧版升级、配置与设备信任保留及 WPF 手动回退。禁止无提示覆盖凭据或重复注册设备。出现回归可独立撤回入口切换。Android 发布流程保持不变。

### 2.1 完善 Linux 设计前先核对共享代码

RelaxDesk.Android.Media 目标为 net11.0，已引用 Core。新端可先直接引用其纯托管实现，不改 Android 入口、MediaCodec、SurfaceView 或 WPF 收帧循环。若需共享内部解析函数，只将有第二个调用方的纯逻辑连同测试下沉到 Core，原 API 留薄封装。禁止 Core 反向引用 Android.Media、复制源码或为改名拆项目。

| 现有实现 | 复用边界 |
| --- | --- |
| AvcAccessUnit、HevcAccessUnit | 共享 NAL 定位、长度检查及参数集范围。保留 Android 带起始码的 CSD 输出，Apple 路径直接消费原始范围。用同一组合法、截断、超长、混合起始码和参数变化样本回归 |
| AvcFrameGate、BoundedAvcQueue | 先对照桌面代次、乱序、丢帧及恢复语义。标准视频只选一个解码准入点，队列已做检查时不再套一层 Gate。序号间断、普通关键帧或 Reconfigure 不直接等于销毁设备。AV1 数据非空不能证明设备可解。恢复请求仍走现有节流 |
| PointerMetadataParser、ViewportMapper | 复用光标形状、版本和热点解析，按需共享坐标数学。桌面保留物理 DPI、负坐标和独立光标，不继承触控缩放上限 |
| Core/Media 下 DeflateBgra、LosslessRgbTiles、LosslessRgbDelta | 按序应用增量，优先上传脏区。跳过显示时保留自上次成功提交以来的全部变化，目标丢失后从完整有效状态重绘或请求恢复 |

### 2.2 Linux x64 先验证 Intel、AMD 的 X11/XWayland 路径

1. Avalonia 管理子窗口和尺寸，渲染线程绑定兼容的 EGL 窗口表面。进程内 libavcodec 管理解码与参考帧，优先尝试 VA-API 硬件帧 → DRM PRIME 映射 → DMA-BUF 导入 EGLImage → OpenGL ES 采样。核对实际输出格式和设备，避免跨 GPU 复制和无故唤醒独显。原生 Wayland 单独验证宿主、缩放与输入，不能假定存在 XID。暂缓 NVDEC 和 Vulkan。
2. 沿用 AvCodecNative.cs 已验证的错误处理和版本检查思路。Windows DLL 搜索及结构布局不直接移植。优先用与目标 FFmpeg 头文件匹配的薄原生接口隔离 ABI，只在边界传压缩数据、目标与结果。不要手写 VA-API 码流解析和参考帧管理，不启动子进程传像素。
3. 先验证 FFmpeg 只读映射的完成同步，测量映射内的等待，不重复无条件同步。按 DRM 对象索引读取各平面的 fd、offset、pitch、modifier，检查 EGL 支持，多平面可能共享一个 fd。映射帧持有的描述符由 FFmpeg 解除引用时释放，自己复制的 fd 才由调用方关闭。导入失败或中途取消也按已取得的资源逆序清理。
4. 保持解码帧及映射所需引用直到 GPU 采样完成。用围栏或等效完成信号回收，禁止逐帧 glFinish 或忙轮询。先测导入开销，再决定是否按设备、解码池代次和稳定表面身份缓存，不能仅凭 fd 或表面编号复用。导入失败先查格式、驱动及设备，再评估 GPU 复制或显式兼容回退。

### 2.3 Linux 原生依赖与实测

- RelaxDesk.Core/Audio/OpusNative.cs 当前在 Windows 判断后排除非 Android 平台。补 Linux 真实版本与编解码探测，保留现有两端行为，失败按协商回退 PCM。
- RelaxDesk.Core/Transport/LibjuiceIceVideoPath.cs 核对 juice.dll、libjuice.so 的实际打包名称、架构及加载路径。复用已有程序集解析器，避免重复注册。用候选收集和实际建链验证。
- 先审计 MobileQuicDatagrams 与 relaxdesk_quic_client 的 ABI、Android 专用依赖、编译与取消语义。可移植时直接复用，名称不影响选择。分别验证数据报、可靠流和 Relay 的现有实现，不假定移动数据报库提供可靠流。新增原生库前检查授权、第三方声明和分发体积。

在 Linux 干净环境检查发布包不含 WindowsDesktop、WPF 或 Windows DLL。按 1C 适配 Linux 文件管理器、系统快捷键、剪贴板和凭据存储，分开记录 X11/XWayland 与原生 Wayland。按阶段一的三组对照方法复用场景和资源检查，使用同机最小原生探针与 Avalonia 回放同一码流，收帧至提交 P95 增量目标不超过一个刷新周期。另测真实 Host 交互、弱网、硬解、按需呈现和功耗，记录显卡、驱动、映射等待、fd 回收与实际回退。提交可复跑命令和真实结果，不以编译或探针代替 Linux 会话测试。

## 阶段三 · 完善 macOS 设计与实现，不测试

基于已完成的桌面实现另开分支。以下为设计起点，届时补齐 macOS arm64 的窗口生命周期、Retina 坐标、输入法和快捷键、Finder 文件与剪贴板、凭据存储、音频权限、Opus、libjuice dylib 与 QUIC 加载和打包方案，完成对应代码。沿用阶段二已提取的参数集解析与桌面会话逻辑。

1. 主线程挂载 NSView/CAMetalLayer，按 backing scale 更新 drawableSize。H.264/HEVC 从共享解析器取得无起始码参数集，创建格式描述，按声明长度字段封装压缩样本。校验每个 NAL 边界，压缩缓冲在系统释放前不得复用。参数集实际变化时先验证原会话能否接受新格式，避免周期关键帧触发重建。
2. 请求实时解码并检查返回值。建会话和重新配置后查询 UsingHardwareAcceleratedVideoDecoder，区分硬解、软解及未知。通过回调上下文关联原帧，处理提交失败、无输出、丢帧和关闭后晚到回调。停止提交后在后台完成或排空异步工作，再释放回调上下文。
3. 复用 Metal 设备、命令队列、管线及 CVMetalTextureCache。优先从 CVPixelBuffer 创建 NV12 或相应位深的平面纹理，GPU 完成颜色转换与缩放。临近提交才获取 drawable，取不到时合并重绘请求。命令完成前保留像素缓冲和纹理包装对象，不逐帧同步等待。系统视频显示层仅在需要时作为实验对照。

本阶段没有 Mac，不安排 macOS 构建验证、自动化、真机测试或性能验收，不用 Linux 数据推断可用性。交付代码、设计和待验证清单，在 PR 及文档明确标注“macOS 未测试”，不宣称可发布。后续有设备再验证签名与启动、真实硬解、Retina、无 drawable 时的休眠、晚到回调释放、输入延迟及功耗。
