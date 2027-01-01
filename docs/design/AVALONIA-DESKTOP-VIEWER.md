# Avalonia 跨平台桌面连接端实施设计

设计基线为 main 的 51770b14f754c60065a9f37579d1a00b5bfa2cca。本文给出后续实现任务，所有平台能力与性能均待验证。实施前对比最新 main，优先采用已经合入的修复。

## 1. 交付范围

新增可独立启动的 RelaxDesk.Viewer.Desktop，目标为 Windows x64、Linux x64 和 macOS arm64，其他架构按原生依赖验证结果扩展。保留现有 WPF Viewer 和 Android 客户端的入口、配置、发布包、更新和支持路径。新端显式选择构建和安装，不接管默认启动命令、文件关联、设备身份或已保存的凭据。Host、Relay、线协议和默认编码参数保持不变。本期不迁移 Android UI，不做 iOS 或跨平台 Host。

以 [Windows 使用指南](../guides/VIEWER-UI.md) 为桌面功能基准。首个可运行版本只验证完整连接与呈现链路。每个平台按功能记录“已验证 / 降级 / 未支持 / 未测”和证据，达到第 5 节要求后才标为功能对齐。现有客户端保持可独立构建，不设替换里程碑。

## 2. 首个交付只新增一个项目

在 src/RelaxDesk.Viewer.Desktop 使用仓库稳定 .NET 11 工具链和稳定 Avalonia。通用目标 net11.0 引用 RelaxDesk.Core，Windows 构建选 net11.0-windows 并条件引用 RelaxDesk.Windows。平台代码先放项目内目录。非 Windows 在干净环境验证依赖图和发布包不需要 WindowsDesktop、WPF 或 Windows DLL。不要引用 WPF 可执行项目。

1. 先记录 WPF 基线，用现有测试固定拒绝授权、切屏、旧帧、重连、接管与断开行为。跟踪 RelaxDesk.Viewer/Connection 下 ViewerWindow.SessionSetup.cs 的 RunAsync、BuildSessionClient 和 ViewerWindow.MediaReceiver.cs 的收帧循环。标出 Dispatcher、控件、窗口句柄和诊断回调的边界。
2. 直接使用 Core 的 SessionClient、ConnectionRecovery、AutoFallbackVideoChannel、DisplayViewerSession 和现有画质策略。沿用 KeyFrameRecovery、VideoStallRecovery、乱序等待、冗余保护和恢复节流。每个会话保留一个媒体接收者、一套恢复决策。UI 负责交互和低频状态，禁止复制整份 ViewerWindow 或另写选路、重连、画质状态机。
3. 无 UI 的通用逻辑按实际调用点移入 Core，Windows 专用部分放 RelaxDesk.Windows。先用窄回调替换确实阻碍复用的窗口访问，WPF 保留原行为。优先公开 API，核对 InternalsVisibleTo 后仅调整必要边界。两个客户端确有共享且不适合放入 Core 的代码时，再评估 Viewer.Core。暂不引入 SDL、插件系统、通用 GPU 资源模型或第二事件循环。
4. 做到真实 LAN 会话可用。地址输入、完整指纹核对、登录、批准或 TOTP、取消、H.264 硬解首帧、独立光标、键鼠、全屏、切屏与断开均可操作。首次仅在内存保留凭据，禁止静默信任或记录敏感数据。并行验证其他平台媒体与依赖探针，探针失败不阻塞 Windows 对照。

## 3. Avalonia 与原生视频区域

共享层只传现有媒体帧、视口和目标变化，接收能力、提交结果与错误。平台持有解码器、纹理、同步对象及呈现器。优先原生直呈，必要时评估 GPU 内复制。只有原生宿主无法满足嵌入要求时才验证 Avalonia GPU 导入、同步与释放成本。CPU 上传为明确记录的兼容路径。

### Windows 先复用原有管线

- 对照 RelaxDesk.Viewer/Rendering/NativeVideoHost.cs。WPF 保留 HwndHost，Avalonia 使用 NativeControlHost，在创建回调中将父 HWND 交给现有 GraphicsDiagnostics.CreateChildWindow，返回子 HWND 的平台句柄。两个宿主共享子窗口创建、消息处理和清理逻辑。WPF 的 WndProc 不会自动迁移，Avalonia 必须显式接入子窗口消息，销毁前解除挂钩，定义唯一销毁方。按物理像素同步尺寸、DPI、焦点及可见性。
- 直接调用 RelaxDesk.Windows/Media 下 MediaDecoder.DecodeSurface → DecodedSurface → D3D11Renderer(surface.Surface, childHwnd)。按兼容设备和目标复用渲染器，沿用 DisplayGpuOutput 的多目标管理。保留 NativePointerDecoder 对元数据的顺序处理及系统光标路径。复用 Win32 扫描码、捕获与焦点丢失处理，避免 Avalonia 与 Win32 重复发送。验证形状、热点和静态画面移动。
- 沿用 MediaReceiver 的 retained、retainedSubmitted、重绘信号、Busy 有界重试、延迟提交、设备恢复和重连快照。窗口变化时重画保留表面，不重复报告首帧。参考现有释放顺序，按解码表面池约束归还旧帧。不得默认新增帧队列、渲染线程或逐帧 Dispatcher 调用。
- 普通工具栏与视频分区。全屏先测独立 Popup 的遮挡、焦点、快捷键和多屏定位，必要时用独立工具窗。显示重连遮罩前隐藏或解绑视频目标，复用已有快照。菜单开合不得反复重建交换链或改变远端分辨率。

### Linux 与 macOS 各验证一条路径

| 平台 | 首先跑通 | 必须验证 |
| --- | --- | --- |
| Linux x64 | X11/XWayland 下由 Avalonia 宿主提供原生子窗口，VA-API → dma-buf → EGLImage → OpenGL ES，先测 Intel、AMD | EGL 窗口配置、平面偏移与步幅、modifier、设备一致性、同步及文件描述符归还。原生 Wayland 单独探测宿主、子表面或合成导入、缩放和输入，不假设存在 XID。NVIDIA/NVDEC 后置 |
| macOS arm64 | 在主线程创建并挂载 NSView/CAMetalLayer，VideoToolbox → CVPixelBuffer → CVMetalTextureCache → Metal | 按 backing scale 设置 drawableSize，核对颜色范围与矩阵。无 drawable 时避免忙等。命令完成前保留像素缓冲和纹理，处理异步回调晚到 |

先用同一测试码流验证实际呈现，再接真实 Host。记录硬解、GPU 复制、CPU 回读及软件回退的实际路径。按现有协商逐项验证 H.264、HEVC、AV1、两种 4:4:4、RGB 无损和 HDR/Main10。区分解码失败与呈现故障，复用 RejectAv1、RejectHevc、RejectHdr 和 RecoverGpu 的决策，禁止因窗口暂时不可见而降级编码。显式无损或高色度不可静默降质。增量 RGB 和光标元数据按序合并后才允许跳过中间显示。

## 4. 正确性与原生依赖

### 帧身份与资源归还

1. 先验证 Windows DecodeGpu 返回表面是否严格对应本次输入。现有 DecodeSurface 用当前输入构造结果，不能直接套用到延迟输出后端。同步契约成立时原样复用。异步后端优先随 API 回传原帧上下文，包含连接实例、解码代次、显示代次、序号、元数据和接收时间。仅无上下文接口时使用经过唯一性验证的有界映射，处理无输出、重复时间戳、取消、冲刷和晚到回调。不得按最近一次输入猜测。
2. 沿用现有接收路径，在解码前按 DisplayViewerSession.AcceptFrame 校验。输出时再次核对连接、解码实例、目标和显示代次，沿用现有 Ready 输入门控。仅当前有效目标成功提交后调用 Presented(generation)。Busy、隐藏、过期或只完成解码均不确认。目标重建后即使显示代次未变，也须验证当前目标可交互。提交时间不等于发光时间。
3. 保持压缩参考链，待显示结果只保留最新有效帧，分别统计硬解内部和 GPU 在途资源。覆盖、失败和取消均由唯一所有者回收。异步回调失效后仍要释放其资源。最小化限制积压，恢复时重画或走既有关键帧恢复。
4. 窗口解绑先撤销目标、阻止新提交，在渲染所属线程停止对旧句柄的访问并确认解绑，再由 UI 宿主销毁一次。关闭前主动发起解绑，意外销毁也要使旧任务失效，防止句柄复用。GPU 在途资源依后端完成信号归还。禁止 UI 与渲染线程相互同步等待。仅换窗口不关闭连接。会话结束时先释放按键和捕获，再取消并观察工作任务，排空回调、释放表面、设备与连接。

### 先排除无法加载的依赖

- RelaxDesk.Core/Audio/OpusNative.cs 当前在 Windows 判断后排除非 Android 平台。补 Linux/macOS 真实版本与编解码探测，保留现有两端行为，失败按协商回退 PCM。
- RelaxDesk.Core/Transport/LibjuiceIceVideoPath.cs 核对 juice.dll、libjuice.so 和 macOS 实际打包的 dylib 名称、架构及加载路径。复用已有程序集解析器，避免重复注册。用候选收集和实际建链验证。
- 先审计 MobileQuicDatagrams 与 relaxdesk_quic_client 的 ABI、Android 专用依赖、编译与取消语义。可移植时直接复用，名称不影响选择。分别验证数据报、可靠流和 Relay 的现有实现，不假定移动数据报库提供可靠流。新增原生库前检查授权、第三方声明和分发体积。

## 5. 后续交付顺序和验收

| 阶段 | 可交付结果 | 退出条件 |
| --- | --- | --- |
| A | 第 2–4 节 Windows 纵向验证及其他平台探针 | 真实 Host 完成授权、首帧、输入、断开。提供 WPF 对照，注明其他平台阻塞。不能只提交空项目 |
| B | Linux、macOS 真实会话 | 各自完成 A 的流程，验证分辨率变化、设备重建、键盘布局、鼠标、全屏、DPI、光标热点、YUV 色彩和静态功耗 |
| C | 完整连接管理 | 主机列表、缩略图、历史、国际化、登录、信任撤销、无人值守接续、访客、Relay 列表与激活、仅设备 ID 连接、候选路径、自动重连与抢占。被接管后不能抢回 |
| D | 桌面会话功能 | 画质菜单和统计、多屏拓扑与独立窗口、原尺寸及缩放、快捷键、组合键、IME、系统音频、按权限启用的麦克风、剪贴板、文件及文件夹传输逐项对照 |
| E | 独立发布与回归 | 分 RID 在干净环境验证安装、升级、卸载、原生依赖和第三方声明。沿用框架依赖发布策略，新包独立命名。原 WPF 与 Android 构建、安装及连接流程无回归 |

B–D 期间主要检查以下边界。

- 输入沿用现有坐标映射，验证黑边、负坐标、混合 DPI、切换显示器、Ctrl 多选、左右修饰键、滚轮和拖动。失焦或断线释放按键与鼠标。物理键与 IME 提交文本避免双发。系统保留组合键提供显式发送菜单。Wayland 与 macOS 分别列出系统限制。
- Opus/PCM 使用现有协商和缓冲策略。音频设备热插拔或麦克风权限拒绝不得中断视频。验证静音、音量、长时同步与重新连接。麦克风能力取决于 Host 和双方授权。
- 文本、HTML、图片、文件列表各自协商。Windows Shell、Linux 文件管理器和 macOS Finder 分开实测双向复制粘贴、取消、重名、目录、断流恢复及剪贴板回环。系统无法延迟提供文件时提供显式收发，标记功能差异。保留授权、路径校验和带宽调度，文件传输不得挤占交互。
- 复用系统安全凭据存储或对应平台服务，缺失时只在内存持有。测试指纹变化、撤销信任、拒绝批准、取消登录和重复打开同一主机。不同客户端不得并发覆盖配置。
- 对每个 RID 核对 ICE、QUIC、音频编解码和图形库。实际发送数据报和可靠流，不能仅凭库加载成功或 System.Net.Quic 可用判定。自动模式测试 UDP 遮断、TCP/WSS 兜底及恢复，强制模式按现有语义报告失败。记录控制、视频、文件实际路径。仅验收当前 main 已有的路径能力。

## 6. 测试和停止条件

按 [基准指南](../BENCHMARKS.md)、[路线图](../ROADMAP.md) 和 [弱网恢复](WEAK-NETWORK-RECOVERY.md) 保存原始结果。以下是建议门槛，尚无新端实测数据。

1. 无硬件测试覆盖伪呈现器延迟输出、乱序回调、切屏、断线重连、窗口提前销毁、取消与重复释放。模拟输入 100 无输出、101 返回 100、切屏后旧回调、Busy 后无新帧重绘和同值句柄复用。断言旧代次不确认、无重复关键帧风暴、已租用表面最终全部归还。沿用 RelaxDesk.Tests 的 Display 和 Transport 用例及 RelaxDesk.Smoke，避免另建测试框架。
2. 同机同 Host、分辨率、编码器、GOP、码率、刷新率和网络条件，对照 WPF 与新端。1080p60 必测，1440p60、4K60 按硬件能力记录。静止文本、连续滚动、拖动窗口及视频各重复至少三次。记录提交帧率、帧间隔 P95/P99、解码与呈现耗时、掉帧、CPU/GPU、内存、显存和回读字节。独立测输入到发光，禁止相加分段 P95。目标为同机输入到发光 P95 增量不超过一个刷新周期。
   同时记录每帧新增 Dispatcher 调用、托管分配、GPU 在途数量和空闲功耗。常规硬解目标为全帧回读 0、无新增完整像素缓冲分配，结合 FullFrameReadbackBytes 和解码读回统计检查。截图、重连 Snapshot 和诊断读回单列。静态桌面仅移动光标时不应触发完整视频重解码。

3. 以正常 LAN、1 Mbit/s 瓶颈、3% 丢包、100 ms RTT 分别对照，再组合并加入文件传输和 UDP 短时中断。区分链路限速与编码目标。记录控制 RTT、最长冻结、恢复用时、关键帧次数、可读性和实际总流量。重复出现回退或停帧恶化时先定位，禁止提高默认码率掩盖差异。
4. 反复切屏、最小化、关闭、取消和重连 100 次，连续运行两小时。检查后台任务、句柄、显存和原生资源是否稳定，静态画面不持续无效重绘。分别回测原 WPF 与 Android 对同一 Host 的授权、首帧、输入、文件和弱网恢复。
5. 每阶段提交实际执行的构建与测试命令、环境、日志摘要、性能对照、已知降级和未测项。缺少硬件时提交可复跑探针及手测步骤，保留未测状态。若出现信任降级、错误代次输入、资源泄漏或旧端回归，停止扩大范围，先修复或回退该次共享提取。新入口应可单独禁用。
