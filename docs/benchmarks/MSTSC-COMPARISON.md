# RelaxDesk 与 MSTSC：能力对照与配置面提升建议

> 状态：差距分析、分阶段实现与验收记录。合成基准和物理双机待测项分别标注。
> 日期：2026-12-06。对照基准：Windows 10/11 自带 `mstsc`（RDP 客户端）与当前 `main` 源码。
> MSTSC 的具体选项随 Windows 版本和组策略略有差异；本文只描述用户可见的界面与 `.rdp` 文件配置面，不涉及未公开注册表开关。

## 0. 结论摘要

- **两者不是同一类产品**：MSTSC 连接的是独立 RDP 会话（虚拟显示器、独立桌面、独立登录），RelaxDesk 共享当前**物理桌面**。多会话、RemoteApp、会话接管这类能力不应作为对标项；真正可比的是"办公操作体验"和"用户可配置面"。
- **Viewer 和 Host 分别管理连接偏好和上限**：Viewer 按设备保存体验档位、影音和输入设置。Host 可限制帧率、码率、分辨率及允许的编码路径。
- **会话显示实际媒体路径**：Viewer 可选择编码偏好、解码与渲染方式。会话菜单显示实际编码器及回退原因。
- **最值得先补的不是"更多滑块"，而是三类东西**：① 后端可选、实际路径可见；② 少量体验档位替代裸参数；③ Host 侧上限与隐私策略。MSTSC 的优势正是"少量档位 + 好默认值"，而不是参数多。
- **协议升级**：Host 和 Viewer 同步切换到新版媒体配置协议。新版确认请求的处理结果，并报告实际生效值，详见 §5。

## 1. 定位差异：哪些能对标，哪些不能

| 维度 | MSTSC / RDP | RelaxDesk | 是否对标 |
| --- | --- | --- | --- |
| 会话模型 | 独立 RDP 会话，虚拟显示与独立登录 | 共享当前物理桌面与交互会话 | 不对标（非目标） |
| 显示器 | 会话内虚拟显示器，可任意分辨率 | 物理显示器，采集后本机缩放 | 部分对标 |
| 编码 | RDP 服务端自动选择 AVC/H.264 等编码 | Host 自动选择硬件/软件 MF 编码器 | 可对标 |
| 传输 | TCP 3389、UDP Shortpath、RDP 网关 | TCP+TLS、QUIC DATAGRAM、P2P/Relay | 机制不同，不逐项对标 |
| 安全 | 域/本地凭据 + NLA + 服务端策略 | 设备审批、证书固定、TOTP、单会话接管 | 机制不同 |
| 部署 | 系统组件，需 Pro/Enterprise 才能被控 | 独立安装包，Home 可用 | RelaxDesk 卖点 |
| 多会话 / 远程应用 / 驱动器重定向 | 有 | 明确非目标 | 不对标 |

结论：下面的对照只覆盖"画面、输入、外设、连接配置、诊断"这些用户能感知的部分。

## 2. 现状能力对照

| 能力 | MSTSC | RelaxDesk 现状 | 差距 |
| --- | --- | --- | --- |
| 视频编码族 | 服务端自动（AVC 等），用户不可选 | H.264 4:2:0（Media Foundation）、可选 4:4:4（外部 FFmpeg）、RGB 无损 Deflate | RelaxDesk 反而可选编码族 |
| 硬件/软件编码选择 | 不可选 | Windows Viewer 可选自动、优先硬件或仅软件，Host 策略可限制，Viewer 显示实际编码器和回退原因 | 已通过 WPF 回环，待补其他设备的硬件对照 |
| 码控 / GOP / profile | 服务端自动 | CBR、峰值受限 VBR、恒定质量及 GOP 可配置，H.264 profile 由编码器选择 | 已接入，支持范围取决于本机 MFT |
| 帧率 / 目标码率 | 无直接选项（由体验档位间接影响） | 15–144 FPS、0.5–100 Mbit/s 档位 | RelaxDesk 更细 |
| 自动质量 | 带宽自动检测 | 基于 RTT、丢包、队列与掉帧（[AutomaticVideoQuality.cs](../../src/RelaxDesk.Core/Media/AutomaticVideoQuality.cs)） | 机制不同，各有取舍 |
| 分辨率 | 连接前设置 + 会话内动态调整 | 连接前与会话内手动上限；Windows Viewer 可按窗口尺寸调整编码上限 | 已实现编码分辨率跟随，物理桌面的显示模式保持独立 |
| 多显示器 | 逐台映射到本地显示器（`use multimon`） | 单屏、并集画布或逐屏窗口，超限布局使用独立媒体流 | 双 4K 合成验收通过，物理混合 DPI 布局待测 |
| 缩放 | 智能缩放 / 本机缩放 | 适应窗口 / 1:1 物理像素 / 自定义缩放（本机） | 接近 |
| 颜色 | 32bpp 为主，色深基本固定 | 4:2:0 / 4:4:4 / 像素无损三档 | 不同模型，不需要色深滑块 |
| 输入 | Windows 键组合归属三选项 | Windows Viewer 设备设置可选本机、远程、仅全屏时远程，保留会话快捷键 | 已实现，待实机验证 |
| 剪贴板 / 文件 / 音频 / 麦克风 | 分项开关（本机重定向选择） | 不提供分项：一次会话审批后提供全部能力（`RequireAll`），属于设计选择 | 不对标；明确不做按功能授权或能力裁剪 |
| 音频 | 播放位置、录制开关 | 系统音频 + 麦克风，音质档位（自动/省流/标准/高/无损） | RelaxDesk 更细 |
| 自动重连 | 有（`autoreconnection`） | 有，带退避、预算与稳定会话判定 | 接近 |
| 公网穿透 | RDP Gateway | Relay/P2P/QUIC，或用 Tailscale/frp 等外部方案 | 不同 |
| 连接配置文件 | `.rdp` 导入导出 | 设备库支持版本化 `.relaxdesk.json` 导入导出 | 已实现 |
| 体验档位 | 有（连接速度 + 性能复选） | Windows Viewer 支持五个体验档位及自定义，设置可按设备保存，会话菜单标记需重连的变更 | 已通过界面回环 |
| 诊断 | 事件日志、连接质量指示 | 统计窗口、诊断日志、阶段耗时 | 接近 |

关于外设能力：RelaxDesk 刻意**不做按功能授权或能力裁剪**——一次会话审批（或受信任设备放行）之后提供全部能力，`SessionCapabilities.RequireAll` 就是这个语义。这与 MSTSC 的分项重定向开关不同，属于设计选择，不是缺口；新增能力仍走现有的会话审批，不增加逐项提示。

## 3. 现有配置项盘点

### 3.1 MSTSC 暴露给用户的配置面

| 类别 | 选项 | 作用 |
| --- | --- | --- |
| 体验 | 连接速度（自动检测 / 56k / 低带宽 / 高带宽 / 局域网） | 一次性设定画质与性能取舍 |
| 体验 | 桌面背景、字体平滑、桌面合成、拖动时显示内容、菜单动画、视觉样式、位图缓存 | 以"关掉什么"换流畅 |
| 显示 | 分辨率、使用所有显示器 | 会话显示配置 |
| 本地资源 | 远程音频播放位置、音频录制、Windows 键组合应用位置 | 外设与输入归属 |
| 本地资源 | 剪贴板、打印机、更多（驱动器/端口/智能卡/USB） | 重定向开关 |
| 高级 | 服务器身份验证策略、Remote Desktop Gateway | 连接与网关 |
| `.rdp` 文件 | `session bpp`、`desktopwidth/height`、`smart sizing`、`dynamic resolution`、`use multimon` / `selectedmonitors`、`bandwidthautodetect`、`networkautodetect`、`compression`、`videoplaybackmode`、`connection type`、`autoreconnection enabled`、`keyboardhook`、`audiomode`、`audiocapturemode`、`redirectclipboard`、`drivestoredirect`、`redirectprinters`、`redirectsmartcards`、`redirectcomports`、`usbdevicestoredirect`、`gatewayhostname` 等 | 批量部署与技术支持 |

需要强调：现代 MSTSC **不提供**编码器、码控、GOP 选择，色深选项也已从界面移除；这些都由 RDP 服务端自动协商（`.rdp` 的 `session bpp` 是旧字段，一般不影响新客户端）。所以 RelaxDesk 在"编码可配置"上不是追赶 MSTSC，而是可以做得比 MSTSC 更透明——前提是默认值仍然自动、且参数有边界。

### 3.2 RelaxDesk 现有配置面

| 位置 | 配置项 |
| --- | --- |
| 全局默认（[ViewerPreferencesStore.cs:9-28](../../src/RelaxDesk.Windows/Connection/ViewerPreferencesStore.cs#L9-L28)） | 全屏、GPU 渲染、记住连接、网络模式（自动/TCP/UDP）、文件限速、缩放、帧率、目标码率、分辨率上限、自动质量、音频质量、RGB 无损、H.264 4:4:4、麦克风设备/增益/静音 |
| 每设备覆盖（`SavedComputer.Preferences`） | 同上整套参数，可逐设备不同 |
| 连接中（会话菜单，[SessionToolbar.xaml.cs:106-142](../../src/RelaxDesk.Viewer/Session/SessionToolbar.xaml.cs#L106-L142)） | 帧率、码率、分辨率上限、自动质量、显示器、缩放、刷新画面、音频、麦克风、统计 |
| Host（[HostWindow.xaml](../../src/RelaxDesk.HostShell/Connection/HostWindow.xaml)） | 监听地址/端口、登录用户名密码、TOTP、受信任设备、系统服务、诊断日志、视频上限及编码路径策略 |
| 命令行 | Host：监听/采集后端；Viewer：大量诊断与契约测试入口 |

Windows Viewer 还提供编码与解码偏好、码控、质量、GOP、渲染和组合键归属。Host 策略见 §7。

## 4. 提升清单

按最初的用户价值和实现风险排序。P0 条目保留设计背景，当前状态见第 2 节及验收记录。

### P0-1 编码器后端可选（自动 / 硬件 / 软件）

- **实现前**：由采集后端决定硬件偏好，初始化或运行失败时回退软件。
- **需求**：Viewer 逐设备选择"自动 / 优先硬件 / 仅软件"；选择进入协议；Host 按策略执行并把**实际生效值**（含编码器名称，如 `NVIDIA H.264 Encoder MFT`）回显；发生降级时给出原因。
- **价值**：部分核显/驱动在滚动文字上有块状伪影，可强制软件编码；低端 CPU、虚拟机、远程桌面里的虚拟机可强制硬件；排障时能复现"到底是哪条路径"。
- **负载保护**：普通桌面的 H.264 软件编码按最近八次编码提交耗时调整发送帧率，目标为编码工作占用约 85% 的帧时间，恢复时逐步升档。当前生效帧率由 Viewer 的实际路径信息显示。该保护只调整帧节奏，独立分辨率策略见 P1-2。
- **4:2:0 软件编码耗时**：Host 先复用两行色度数据，再用 SSE2 每批处理四个像素的五点滤波和加权。同机三轮 2560×1440 编码 P95 从 51.82–52.09 ms 降至 10.05–10.25 ms，233 组预编码 NV12 样本的字节摘要一致。已通过 Viewer 负载保护、实屏缩放和独立流硬编回退检查。[基准与复测命令](../../benchmarks/2026-12-07-software-h264-encode.md)
- **办公滚动回环**：本机 2560×1440 HDR 的绘制到 WPF 提交 P95，基线软编为 208.58–215.62 ms，优化后软编为 130.66–132.98 ms，硬编为 123.95–131.49 ms。位图探针可指定软编或硬编，并核对每个提交帧使用的路径。两台 Windows 设备经实际链路的结果待采集。[实屏 A/B](../../benchmarks/2026-12-07-software-h264-encode.md#1440p-实屏办公滚动)
- **实屏采样节奏**：在同一 2560×1440 HDR 桌面，连续靶面恢复 WPF 默认合成后，WGC 源帧间隔 P95 从 62.50 降至 41.67 ms。同一 Host 的 4:2:0、4:4:4 和 RGB 实屏回环提交达到 26.81–28.88 FPS，独立靶面的硬编回环达到 28.94–29.40 FPS。靶面准备、源帧到接收及 WPF 提交现在可以分别计时。[靶面与采集对照](../../benchmarks/2026-12-07-software-h264-encode.md#连续靶面的-wpf-合成对照)
- **帧率与待采集时间**：30 FPS 档将采集等待计入 Host 帧预算后，4:2:0 软编在五对 1440p HDR 回环中的提交 FPS 中间值由 28.58 升至 29.62，绘制至提交 P95 中间值由 71.10 降至 60.93 ms。60 FPS 档已进行显式协商和短样本测试，同机 4:2:0 硬编的 WPF 提交为 46.03–47.73 FPS。保持相同名义滚动速度的双机对照仍待采样。[档位与调度对照](../../benchmarks/2026-12-07-software-h264-encode.md#30-与-60-fps-的实屏档位对照)
- **WGC 高帧率采集**：在 144 Hz HDR 实屏中，60 FPS 档将 WGC 最小更新间隔从 16 ms 调整至 8.33 ms，直接采集从约 48 提升至 58.91 FPS。两对生产回环中，4:2:0 硬编的 WPF 提交从 44.68–48.27 提升至 55.82–59.13 FPS，软编从 44.17–44.31 提升至 54.28–55.27 FPS。尾延迟随轮次波动。30 FPS 档恢复系统默认间隔，解包后的 Host 和 Viewer 已通过本机实屏复测。[WGC 对照和解包验证](../../benchmarks/2026-12-07-software-h264-encode.md#wgc-高帧率采集间隔)
- **30 秒稳态复测**：两对硬编实屏回环的提交从 47.60 提升到 55.70–56.12 FPS，绘制至 WPF 提交 P95 从 46.58–46.76 升至 48.25–48.90 ms。另有一轮基线 4:4:4 和两轮新版 4:4:4 完成全窗口。已保留无法取得有效靶面标记的样本，双机对照仍待实测。[稳态样本与边界](../../benchmarks/2026-12-07-software-h264-encode.md#30-秒稳态复测)
- **解包角色的 60 FPS 合成稳态**：同一对解包应用在 1440p 下正序和反序各测试五种模式，每轮测量约 30 秒。WPF 提交为 58.83–59.03 FPS，提交间隔 P95 为 18.46–18.96 ms。4:4:4 解码 P95 为 9.47–9.60 ms。实屏工作负载及物理双机性能仍待测。[各模式记录](../../benchmarks/2026-12-07-software-h264-encode.md#解包角色的-60-fps-合成稳态)
- **验收**：`test-software` 采集后端已存在，可做端到端契约；双机 A/B 用现有 `--office-text-quality software|hardware` 与 `--text-quality-suite` 对比文字清晰度，用 `scripts/measure-resources.ps1` 对比 CPU/GPU。

### P0-2 体验档位（预设）替代裸参数

- **实现前**：帧率、码率、分辨率与自动质量需分别配置。
- **需求**：5 个档位（办公 / 文字清晰 / 视频流畅 / 省流弱网 / 兼容模式）+ 自定义；选择档位即写入一组参数；手动改任一参数退回"自定义"（与 MSTSC 体验页的行为一致）。
- **落点**：`ViewerPreferences` 增加档位字段；连接属性「画面」页与会话菜单共用同一套映射；每设备可覆盖。
- **风险**：档位与逐设备覆盖、自动质量之间的优先级要明确（建议：档位是参数模板，自动质量是运行时策略，二者不互相改写）。
- **验收**：契约测试覆盖"档位 → 参数组 → 持久化 → 连接时应用"；更新 [VIEWER-UI.md](../guides/VIEWER-UI.md)。

### P0-3 解码与渲染策略（纯 Viewer，本地生效，不改协议）

- **实现前**：GPU 渲染开关控制显示路径，解码偏好固定为硬件优先。
- **需求**：解码"自动 / 硬件 / 软件"；渲染"GPU / 兼容位图"；垂直同步"开 / 关"（关 = 更低延迟，可能撕裂）；缩放过滤"线性 / 最近邻"（1:1 时文字更锐）。
- **价值**：驱动兼容、虚拟机、低端机、录屏/串流场景；比编码器选择风险低得多，且完全本地。
- **风险**：组合数量膨胀。只暴露 3 个选项，其余保持内部自动。
- **实现**：Windows Viewer 的 GPU 渲染可选择垂直同步。开启时以间隔 1 提交，关闭时以间隔 0 提交，并在 DXGI 报告支持时请求允许撕裂。调整窗口大小时保留交换链的创建标志。缩放过滤可选自动、线性和最近邻，适用于位图渲染和 GPU 着色器。GPU 驱动视频处理器回退时采用驱动的缩放算法。物理像素 1:1 保留直接采样。[DXGI 可变刷新率文档](https://learn.microsoft.com/windows/win32/direct3ddxgi/variable-refresh-rate-displays)
- **验收**：用 `--viewport-contracts` 检查 WPF 过滤模式，用原生探针的 `--viewport-render-contracts` 检查选项、GPU 缩放边缘像素及资源回收，另在实机观察垂直同步的延迟和画面表现。
- **提交验证**：本机 DXGI 报告支持允许撕裂。GPU 探针验证关闭同步时 `Present` 使用 `0x208`，开启时使用 `0x8`，调整窗口大小后关闭同步仍使用 `0x208`。旧版和新版 DLL 各运行两次 1640×640、120 帧的 WPF 合成回环。旧版的 `Present` 调用 P95 为 0.18–0.39 ms，新版为 0.19–0.41 ms，四轮均无整帧读回，接收到提交的 P95 均在 0.90–1.00 ms。新版也通过共享 GPU 画面、独立双 4K 窗口、单窗口回退及断开资源回收的回环。日志位于 `build/mstsc-vsync-present`。实际刷新率、撕裂表现与输入到发光仍待外部测量。

### P0-4 实际路径与回退原因可见

- **实现前**：Host 控制台记录编码器名称，Viewer 只显示编码格式和软硬件路径。
- **需求**：会话菜单/统计中显示：编码器 MFT 名称、硬件与否、码控模式、GOP、实际编码分辨率、回退原因；降级时在会话里提示一次。
- **实现**：H.264 4:2:0 的连接信息还显示最近成功呈现的帧实际使用的硬件或软件解码路径。编码、解码和 GPU／位图显示标签分别随实际路径更新。
- **诊断 ZIP**：`session.json` 的 `presentedVideo` 记录最近提交帧的序号、代次、实际编码、尺寸、软硬件路径和运行期回退原因。`encoder` 只使用与该帧一致的编码诊断，可用于核对码控、GOP、QP 和生效限帧。ZIP 只导出枚举与数值等字段，编码器名称继续在实时连接信息中查看。
- **诊断验证**：本机 4:4:4 合成回环导出的 `presentedVideo` 显示位图、CQ 和 GOP 1。终止 Host 的 FFmpeg 后，回退用例确认路径更新为第 2 代 4:2:0 并包含回退原因。独立统计回环导出 1640×640 的硬编、硬解、位图、CBR 和 GOP 90。工具栏代次匹配、重连清空和 ZIP 隐私检查均通过。日志位于 `build/mstsc-presented-video-diagnostics`。
- **会话提示**：位图和 GPU 路径均在硬编故障后的首帧呈现时提示一次，8 秒后自动收起。工具栏继续显示实际编码器和原因。`encoder-runtime-fallback` 验证位图提示的生命周期。`encoder-runtime-fallback-gpu` 验证 GPU 呈现后的原生提示窗口、透明命中测试和自动关闭。
- **价值**：用户报障时第一手信息；避免"以为在用硬件编码"。

### P1-1 码控与质量参数

- CBR、峰值受限 VBR、恒定质量（CQ）、质量等级和 GOP 秒数已接入。B 帧维持 0 以满足低延迟顺序输出。两种本机 MFT 已验证 slice 控制，当前整帧传输仍会丢弃不完整的帧，保留编码器默认分片。[多 slice 实测](../../benchmarks/2026-12-06-h264-slice-probe.md)
- **动机**：CBR 在静态办公画面下浪费码率，在滚动时又可能不够；文字场景更吃质量而不是码率。MSTSC 不暴露这些，但 RelaxDesk 可以给出"默认自动 + 高级可调"。
- **风险**：不同厂商 MFT 对属性支持差异大（设置失败必须可探测）；CQ 模式下码率不可控，弱网可能爆量，需要同时提供码率上限。

### P1-2 自适应策略参数

- [自动画质策略](../../src/RelaxDesk.Core/Media/AutomaticVideoQuality.cs) 以至少 4 秒为采样窗口，连续 2 个拥塞窗口降档，常规升档在流畅优先和省流优先模式下分别需要 6 和 8 个健康窗口。拥塞降档后，连续 3 个窗口达到画面交付和链路稳定要求时，可以提前逐级回升至降档前的帧率和码率。全部变更之间至少间隔 10 秒。
- Windows Viewer 已提供码率和 FPS 上限、流畅优先或省流优先、允许自动降低分辨率。省流优先从较低的码率起步，拥塞时更快降低码率，恢复后逐步提高码率。
- Windows 和 Android Viewer 在同一会话内记住 Host 已确认的帧率、码率和分辨率上限。即使随后降档时 Host 回报无需夹取，自动画质仍保留已知上限，并跳过生效值相同的请求。WPF TLS 回环在 15 FPS、2 Mbit/s、720p 的限制下复现并验证了重复请求修复，也检查了手动调档仍能收到 Host 的限制原因。原始日志位于 `build/mstsc-latched-host-video-limits`。
- Windows Viewer 开启自动画质时，文件传输限速按 Host 已确认的目标码率计算，文件通道建立和重新附加时均使用当前会话值。WPF TLS 回环确认 2 Mbit/s、100 kbit/s 和恢复至 2 Mbit/s 时，文件载荷上限分别为 62,500、3,125 和 62,500 字节/秒。待确认的请求不会提前调整限速。窗口跟随、切换手动画质及文件续传回归通过。日志位于 `build/mstsc-confirmed-file-budget`。
- 手动分辨率上限从首帧协商开始生效。跟随窗口时，窗口上限在发出请求前应用，关闭跟随后恢复自动画质自己的分辨率目标。拥塞降档会保留已降下来的分辨率上限。核心测试覆盖 CPU 已降到 720p 后再次拥塞，WPF 回环覆盖自动模式的首帧 720p、降档和重新启用自动画质。位图与 GPU 的窗口跟随用例以及软件编码压力降到 720p 的合成回环均通过。日志位于 `build/mstsc-auto-resolution-composition`。
- 关闭分辨率自动降低后，码率和 FPS 仍可自适应，编码高度按手动上限请求。Host 的分辨率上限仍生效。
- 启用分辨率自动降低后，Viewer 会观察当前已呈现代次的 Host 软编限帧状态。连续两个有效采样窗口处于 CPU 限帧时，Viewer 请求更低一档编码分辨率，最低请求档为 720p。仅由软编压力触发时，保留目标码率和帧率，并沿用自动画质冷却时间。核心与 WPF 状态契约已验证 1080p 降到 720p，真实低端设备仍待测。
- Host 心跳上报 QUIC 视频发送端 RTT。B 档本机回环中，使用发送端 RTT 的实验在约 5 秒时降档，控制 RTT 对照约需 25 秒。解除限流约 42 秒后，两组分别恢复到 14 和 27 FPS，默认策略继续使用控制 RTT。[真实 QUIC 对照](WEAK-NETWORK-TESTING.md#本机-quic-画质对照)
- Host 心跳也上报发送队列满时暂停采集的累计时间。TCP 视频路径的等待达到采样窗口的 20% 时，Viewer 将该窗口计为拥塞，覆盖 C 档回退到 TCP 后队列满但丢帧数为零的情况。QUIC 视频路径的等待用于诊断。[本机弱网对照](WEAK-NETWORK-TESTING.md#本机-quic-画质对照)

### P1-3 显示器

- Windows Viewer 按设备记住最近一次成功显示的手动选择。重新连接时仅在当前 Host 授权范围内按物理显示器标识恢复。显示器缺失、替换或不在当前授权范围内时，保留 Host 的初始选择。
- 「所有显示器」在混合 DPI 或旋转的布局中沿用物理像素画布，菜单提示可切换到单独的显示器。
- Windows Viewer 的 GPU 和兼容位图渲染均可从显示器菜单打开逐屏窗口。超出单帧上限的布局使用独立媒体流。
- 相关代码：[DisplayTopology.Select](../../src/RelaxDesk.Core/Display/Displays.cs#L29-L31)（`all` 为并集）、[HostDisplaySession](../../src/RelaxDesk.Host/Media/HostDisplaySession.cs)。

#### 逐显示器窗口的设计验证

选中「所有显示器」后，在会话显示器菜单选择「为每台显示器打开窗口」。各窗口从同一个解码帧裁出自己的物理像素区域，可独立移动和调整大小。主会话保留总览和会话工具栏。附属窗口使用本机 Windows 系统组合键，普通键鼠输入按焦点和当前 Host 权限发送。选择单屏、拓扑变化或断开会关闭这些窗口。

前台逐屏窗口在点击或滚动前同步已按住的 Ctrl、Shift 和 Alt，失焦时释放已转发的修饰键。独立流窗口的修饰键按下和指针操作携带同一个显示器 ID 与代次。`--display-pointer-input-contracts` 在本机以自有 WPF 窗口和 HWND 检查共享画布和独立流的位图、GPU 输入入口，核对 Win 键归于本机、修饰键先于指针操作、失焦仅释放一次及后台操作被拒绝。该验证检查 Viewer 队列，物理键盘和两端实际输入仍按双机清单复测。[双机复测](../acceptance/PHYSICAL-ACCEPTANCE.md#mstsc-对齐双机复测)

本次 Release 回归通过 4 个逐屏指针场景、92 项 WPF 输入适配检查、445 项 WPF/原生键盘路由检查及 4 个实际 Host/TLS 合成逐屏用例。日志位于 `build/mstsc-display-pointer-input`。

GPU 模式下，解码线程复用同一帧提交各窗口的交换链。WPF 在释放交换链后关闭对应的 HWND。原生探针验证各窗口的裁切像素和零整帧 CPU 读回，Viewer 的 `--gpu-display-session-contracts` 验证回环会话中的多窗口提交、单窗关闭和会话资源回收。

[DisplayWindowLayout](../../src/RelaxDesk.Core/Display/DisplayWindowLayout.cs) 验证了几何契约。它按同一套边缘舍入规则划分降采样帧，避免相邻窗口的边界重叠或遗漏。输入先从各窗口视口换算到源显示器的物理像素，再映射到 Host 现有的虚拟桌面坐标。旋转已体现在 Host 发布的物理矩形内。旧拓扑代数、窗口黑边、未获授权的区域及重叠布局均有回退路径。

| 合成布局 | 虚拟桌面像素 | 显示器像素合计 | 验证结果 |
| --- | ---: | ---: | --- |
| 1920×1080 主屏和左上方 800×1280 竖屏 | 3,590,400 | 3,097,600 | 一个 2720×1320 帧可切成两个无重叠区域。画布额外包含 492,800 像素 |
| 两台并排 3840×2160 显示器 | 16,588,800 | 16,588,800 | 双屏并集超过 8,294,400 像素的单帧限制。各屏独立符合该限制，本机已测双路编码负载。[双路 4K 基准](../BENCHMARKS.md#concurrent-4k-h264-encoding) |

用 `RelaxDesk.Tests.exe --display-window-layout` 复核分区、输入和画布上限。Viewer 的 `--display-session-contracts` 验证三个 WPF 窗口共享帧、取样像素与原区域一致，并随单屏切换关闭。在同一混合 DPI 双屏环境中仍需对比单画布与多窗口，记录 p95 显示耗时、窗口之间的显示时间差、每帧读回字节及解码次数。区域编码或多路编码需另测 Host 编码负载、总码率与失效区域恢复。

在 Viewer 开启「详细文件日志」后连接，使用 GPU 渲染并选择「所有显示器」。在同一会话中保持分辨率、视频设置和桌面负载一致，先测总览，再打开逐屏窗口各测一段，最后断开以写出最后一组数据。在 `%LOCALAPPDATA%\RelaxDesk\logs\viewer.log` 中按 `correlation_id` 和 `group` 对应三类记录。比较显示器代数、视频代数和帧尺寸相同的 `window_count=0` 与 `window_count=2` 两组。

- `shared_gpu_frame_group` 每个成功解码的共享帧计一次 `decoded_frames`，同时累计 `decode_readback_bytes`。`window_skew_p95_ms` 衡量同一新帧在所有附属窗口提交完成时刻的极差，只对各窗口均完成提交的帧取样。
- `shared_gpu_canvas` 和 `shared_gpu_window` 分别记录总览和各附属窗口的 `receive_to_submit_p95_ms`、提交尝试与成功次数、`render_readback_bytes`，以及隐藏、遮挡和 DXGI 忙的次数。计时从 Viewer 收齐媒体帧起，到 DXGI 提交调用返回为止。每组分位数保留最近 4096 个样本，解码、提交次数和读回字节累计整组，保留帧重绘不计入这些指标。

`--gpu-display-session-contracts <Host.dll>` 使用同一 1640×640 合成 TLS 会话对照总览与总览加三个平铺窗口。两轮各测约 2 秒，总览单独提交的 P95 为 0.95–0.97 ms。打开附属窗口后，总览分别提交 66/67 和 69/69 帧，各附属窗口提交 10–12 帧，55–59 次 DXGI 忙，隐藏和遮挡均为零。同帧窗口提交时间差的 P95 均为 13.90 ms，解码与呈现整帧读回均为 0 字节。原始日志位于 `build/mstsc-shared-gpu-metrics/run-{1,2}--gpu-display-session-contracts.txt`。

GPU 交换链改为各自最多排队一帧。渲染线程在绘制前查询本窗口的 DXGI 就绪状态，忙时继续处理其他窗口。使用相同 Viewer 和 Host、仅替换 Viewer 原生 DLL，以新、旧、新、旧、新顺序复测。旧版每个附属窗口提交 8–11 帧（11%–16%），新版每个窗口提交该轮全部 67–71 帧，附属窗口忙计数降为 0。单画布接收至提交 P95 从 0.84–0.86 ms 变为 0.87–1.08 ms，总览加附属窗口时的总览 P95 从 6.87–6.90 ms 变为 6.87–6.93 ms。同帧窗口提交时间差的 P95 约为 13.9 ms，解码和呈现整帧读回为 0。原始日志位于 `build/mstsc-shared-gpu-swapchain/ab-*.txt`。[DXGI 多交换链说明](https://learn.microsoft.com/en-us/windows/win32/direct3ddxgi/dxgi-multiple-swap-chains) [逐交换链延迟设置](https://learn.microsoft.com/en-us/windows/uwp/gaming/reduce-latency-with-dxgi-1-3-swap-chains)

最终构建通过 38 项原生 GPU 裁切、滤镜、指针与 VSync 检查，以及 Viewer 最小化恢复、同尺寸代次复用、双 4K 各自重绘与单屏位图回退。回环用例也检查至少一半的新解码帧在同一轮提交中到达全部附属窗口。日志位于 `build/mstsc-shared-gpu-swapchain/verified*.txt`。

`-VerifyMstscVideo` 也会用解包后的 Host 和 Viewer 执行共享窗口用例。自包含 Windows x64 角色包 `0.4.2-roles.20261207-024426.g9511ea7` 同时启用 `-VerifyMstscVideo -VerifyAdaptiveIce -VerifyDirectQuicReconnect`，通过 139 项断言。合成共享场景中总览和三个附属窗口各提交 67 帧，整帧读回为零。角色 ZIP 位于 `build/mstsc-swapchain-roles-9511ea7`，报告为 `build/mstsc-swapchain-verify-9511ea7/result.json`。本轮跳过机器级服务预览，物理双机和混合 DPI 双屏仍待测。

独立帧布局已通过双 4K 几何验证。每屏按自己的帧预算确定裁切和缩放。布局仅返回已获授权的显示器，输入沿用当前拓扑代数。

独立媒体流在已认证的可靠通道上先绑定显示器 ID、拓扑代数与编码尺寸，再发送 RDM2 帧。不同显示器可以使用相同帧序号。接收端拒绝未授权的显示器、过期拓扑和尺寸不匹配的帧。每个拓扑作用域只允许每屏绑定一条流，关闭作用域会释放已绑定和正在绑定的流。`RelaxDesk.Tests.exe --display-video-channel` 验证绑定、去重、单流替换与关闭。

Host 附件路由支持绑定显示器与拓扑代数的一次性票据。证书固定 TLS 回环验证了错屏、旧代数、错误通道、过期与重放均被拒绝。已批准、已就绪的普通桌面「所有显示器」会话可响应逐屏请求，最多并行两条独立采集流。超限布局有 Host 码率上限时，主预览和两条逐屏流各预留三分之一的编码目标预算。低于三个编码器的最低配置总和时只提供主预览。常规共享画布有上限时继续使用画布裁切。`--dual-4k-bitrate-budget-contracts <Host.dll>` 验证 6 Mbit/s 上限对应三路各 2 Mbit/s 的编码配置。短时线路吞吐与协议开销需另测。

Viewer 的位图逐屏窗口会在直连会话中请求独立媒体，并用当前会话确认的 Host 指纹建立 TLS 附件。独立流收到解码帧后替换画布裁切，流不可用或结束时回到画布裁切。WPF 回环分别验证了无独立流时的画布回退，以及 `--independent-display-window-contracts <Host.dll>` 中两条独立流经 Host 发票、TLS 附件绑定、解码后进入正确的窗口。

主画布换用同尺寸备用位图时，共享裁切窗口跟随新位图，已绑定独立位图流的窗口继续显示各自的画面。`--independent-display-window-contracts <Host.dll>` 在两条独立流已经显示且同一会话仍有共享裁切窗口时替换画布位图，核对独立图像引用和共享裁切来源，再切换显示器并确认清理。

当「所有显示器」的并集超出帧预算、各显示器单独符合预算时，Host 主会话先呈现主屏，同时授权各屏。Viewer 可打开最多两个独立窗口。独立窗口从首帧起按显示器 ID 和拓扑代数发送远程输入，指针使用目标屏本地坐标。Host 只向当前独立流对应的获授权显示器转发。`--dual-4k-display-window-contracts <Host.dll>` 用合成双 4K 拓扑验证主屏预览、菜单入口、两个全分辨率位图窗口的像素、输入目标及断开清理。

超限布局下，启用了 GPU 渲染的 Viewer 为每条独立 H.264 流创建专用解码器和交换链。`--dual-4k-gpu-window-contracts <Host.dll>` 验证两路各自提交显示、静止画面随窗口缩放重绘、整帧读回为零，且交换链先于窗口释放。物理双机仍待验收。

单路独立 GPU 解码或呈现不受支持时，Viewer 会在原窗口内重新连接位图流。另一屏继续使用它自己的 GPU 交换链。`--dual-4k-gpu-fallback-contracts <Host.dll>` 注入单屏 GPU 初始化失败并验证该回退。

关闭独立窗口会关闭对应的 TLS 流。Host 在检测到对端关闭时结束该屏的采集并释放附件槽，即使桌面静止。双 4K 的位图和 GPU 回环均覆盖了单流关闭、同屏重连及另一屏持续显示。

超限布局中，单路 TLS 中断会暂时停止该窗口的远程输入，并在当前会话和配置代次内尝试重新绑定。重试窗口为五秒，新流呈现首帧后恢复输入。短时间内反复中断时复用当前重试窗口，避免持续重建附件。`--dual-4k-stream-recovery-contracts <Host.dll>` 在主预览和两路 GPU 窗口已呈现后断开其中一路，验证原窗口和 GPU 子窗口继续使用，另一条流保持连接。该用例亦纳入 `-VerifyMstscVideo`。

逐屏 TLS 完成绑定后，Viewer 最多等待五秒获取可解码的首帧。若超时，超限布局中的原窗口会走同一重绑流程。首帧解码成功后取消计时，GPU 窗口可等待可见时再呈现，输入在首帧呈现后开启。`--dual-4k-first-frame-timeout-contracts <Host.dll>` 验证 Host 保持单路 TLS 打开而延迟发送首帧时，Viewer 关闭旧附件并重新绑定。追加 `bitmap` 可复测位图路径。本机两路首帧提交时间差分别为 5.14 秒（GPU）和 5.13 秒（位图），包含注入的等待时间。GPU 用例纳入 `-VerifyMstscVideo`。

独立流按会话当前生效的帧率、单流目标码率和分辨率上限启动，并携带相同的视频配置代数。配置切换后旧流终止。超限布局在主预览呈现新代数后，原窗口会在五秒内尝试重新绑定，新流的首帧呈现后恢复该窗口的输入。双 4K 位图和 GPU 回环覆盖了切换到 15 FPS、2 Mbit/s 时原窗口重新显示新流。6 Mbit/s 总预算的回环另验证了 Viewer 请求 15 FPS、7 Mbit/s 时，Host 将单路目标限制为 2 Mbit/s，两窗仍能重新绑定。

超限布局的窗口从 Viewer 收到有效的配置确认或编码器回退通知起暂停旧画面的新输入。Viewer 通过会话控制通道释放已经按下的键和按钮。上一代的延迟呈现回调无法恢复输入或发起重绑。只有当前代数的独立流提交首帧后，该窗口才恢复接收输入。`--display-pointer-input-contracts` 覆盖位图窗口收到设置确认及 GPU 窗口收到主动回退通知时的暂停、释放、等首帧与恢复。

本机 Release 验证通过上述输入回归及七个 Host/TLS 合成双 4K 用例，覆盖位图与 GPU 在原窗口重绑、单流中断、两种渲染路径的首帧超时、GPU 回退到位图和三路码率预算。日志位于 `build/mstsc-independent-input-generation-final`。

逐屏重绑现在由本机旧附件关闭触发首个申请。Host 暂时无法提供附件时，Viewer 仍以 150 ms 的间隔重试，总窗口为五秒。GPU 或位图提交当前代数首帧后，重绑等待结束。

使用同一个 Host 与原生 DLL，双 4K 合成 TCP/TLS 的三种场景各交替测三对。从开始重绑且本机旧附件已关闭的较晚时刻计时。画质切换的每组记录两个窗口，单流中断仅记录受影响的窗口。

| 场景 | 可申请至首个申请的范围（改动前 → 改动后） | 可申请至新首帧提交的中位数（改动前 → 改动后） |
| --- | ---: | ---: |
| 位图画质切换 | 107.70–115.00 → 2.30–5.96 ms | 336.54 → 269.68 ms |
| GPU 画质切换 | 116.63–121.75 → 1.12–3.92 ms | 317.71 → 202.73 ms |
| 单路 GPU 流中断 | 149.99–150.99 → 0.10 ms | 331.90 → 181.35 ms |

Viewer 详细日志的 `display_rebind_request` 记录 `ready_to_request_ms` 和本次会话的申请时刻。按 `request_sequence` 与 `display_media_receive` 中对应的 `first_submit_session_ms` 配对可复核延迟。本次日志位于 `build/mstsc-display-rebind-after/comparison`。计时止于 WPF 位图或 GPU 提交，双机与屏幕发光时刻仍待测量。

同次 Release 回归通过逐屏输入、位图与 GPU 首帧超时、GPU 回退到位图、单屏硬解回退到软解及码率预算用例。两个首帧超时用例中，首次申请均在本机旧流关闭后约 0.11 ms 发出，约 150 ms 后再次申请并恢复画面。

每条独立 H.264 流沿用会话请求的 GOP 秒数，并按该流的帧率重新计算帧数。双 4K 预算回环中，两路软件 MFT 在 30 FPS 时均回读 60 帧 GOP，在 15 FPS 重新绑定后均回读 30 帧 GOP。

独立 H.264 流也接收会话请求的码控和质量参数。双 4K 预算回环中，两路软件 MFT 在重绑定前后均回读峰值受限 VBR 及 2 Mbit/s 目标。小码率按每帧预算降低发送节奏。CQ 超出该流预算时，Host 丢弃超限帧并记录原因，再用 CBR 关键帧恢复原绑定。合成用例 `--independent-display-quality-budget` 覆盖 100 kbit/s 带来的 6 FPS 上限，以及同一解码器连续解码回退前后的关键帧。线路吞吐和其他硬编驱动待测。

逐屏软编复用该流的 DXGI 读回缓冲及缩放输出缓冲。缓冲仅供编码线程使用，在重绑定时随旧编码器释放。像素契约验证了连续缩放时重复写入同一输出缓冲。本机 2560×1440 单屏已通过 GDI 软编缩放到 1280×720，以及 DXGI 全分辨率硬编的证书固定 TLS 首帧验证。

Viewer 为每条独立位图流复用一块 BGRA 解码输出缓冲。运行 `RelaxDesk.Viewer.exe --dual-4k-display-window-contracts <Host.dll> sustained`，可让两条合成 4K TLS 流各提交 12 帧并核对末帧变色。早期对照中，解码工作线程的每流托管分配从 398.14–398.16 MB 降至 33.18–33.26 MB，包含一次像素缓冲分配。该计数覆盖解码调用。对照日志位于 `build/mstsc-sustained-independent-before` 和 `build/mstsc-sustained-independent-after`。

每条独立位图流在建立 TLS 附件期间尝试预分配两张 WPF 位图。解码线程写入未显示的后备缓冲，UI 线程负责锁定、标记更新范围、解锁和切换显示源。两张位图复用同一分辨率的表面，逐帧分配改为每条流建立时的分配。[WPF 后备缓冲线程规则](https://learn.microsoft.com/en-us/dotnet/api/system.windows.media.imaging.writeablebitmap.backbuffer?view=netframework-4.8.1)

固定同一个 Host、原生 DLL 和双 4K 合成 TCP/TLS 源，硬解、软解各交替测三对，每轮两路各提交 12 帧并检查末帧变色。两种解码模式的每流位图创建数都由 12 降到 2。下表为各构建六条流的分位数中位值。

| 独立流 | 位图提交 P50（改动前 → 改动后） | 位图提交 P95（改动前 → 改动后） | 会话至首帧提交（改动前 → 改动后） |
| --- | ---: | ---: | ---: |
| 硬解 | 8.79 → 2.13 ms | 11.38 → 11.16 ms | 696.78 → 693.28 ms |
| 软解 | 8.59 → 2.00 ms | 9.75 → 10.46 ms | 866.98 → 876.21 ms |

改动后的逐帧 UI 回调 P95 为 0.10–0.60 ms，建连阶段的位图预分配已计入会话至首帧提交。表面数量反映分配次数，常驻物理内存和双屏实机帧率需另测。原始对照日志位于 `build/mstsc-bitmap-reuse-warm/comparison`。

同次 Release 回归通过共享画布裁切、共享画布上的独立流、双 4K 首帧超时恢复、GPU 到位图及硬解到软解回退。主 Viewer 通过指针与视口契约，2560×1440 HDR 单屏实屏的 30 帧 4:4:4 位图提交也通过。

独立位图窗口沿用会话的解码偏好。自动及硬件优先使用 D3D11 解码并读回 BGRA，软件模式直接走软件解码。硬解初始化失败时在当前绑定上切换软件解码。运行中失败时只重新绑定该屏，Host 发送新关键帧后恢复窗口画面与输入。该窗口在后续配置代次继续使用软件解码。逐屏诊断的 `bitmap_decoder` 记录实际路径。

在本机双 4K 合成 TLS 回环中，使用相同的原生 DLL 和编码帧，按硬、软、硬、软、硬顺序对照。每轮两路各提交 12 帧。软件解码的每流 P50 为 147.78–150.53 ms、P95 为 159.15–162.07 ms。硬件解码连同 BGRA 读回的 P50 为 11.56–18.35 ms、P95 为 51.62–63.70 ms。软硬两组的位图提交 P50 均约 8–9 ms。对照日志为 `build/mstsc-independent-hardware-readback/bitmap-readback-ab-*.txt` 及 `build/mstsc-sustained-independent-after/bitmap-readback-ab-*.txt`。

可在同一命令后将 `sustained` 换成 `sustained-software`、`sustained-hardware` 或 `sustained-hardware-fallback` 复跑。后者在左屏第四帧注入硬解故障，验证左屏在原窗口软件解码至末帧、另一屏持续硬解，以及下一配置代次保留各自的路径。自动及三种测试模式均通过，日志位于 `build/mstsc-independent-decode-mode`。物理双屏及实测持续帧率待测。

Windows x64 的软件 NV12 转 BGRA 复用了亮度块和双边插值权重，并用 SSE2 一次舍入 RGB 三个通道。采样位置、BT.709 参数和舍入规则与此前一致。详细日志增加 `decode_color_conversion`，可单独观察色彩转换。

单路对照在三个分辨率分别复用同一组 20 张 H.264 帧，每轮预热 4 帧，基线和各优化版交替测三轮。三种尺寸的解码后 BGRA SHA-256 均一致。

| 分辨率 | 基线整帧解码 P95 | 复用权重后 P95 | 并行舍入后 P95 | 四像素插值后 P95 |
| --- | ---: | ---: | ---: | ---: |
| 642×358 | 5.31–5.39 ms | 4.40–4.60 ms | 3.02–3.03 ms | 2.16–2.28 ms |
| 1280×720 | 18.13–18.33 ms | 14.52–15.05 ms | 8.43–8.56 ms | 5.52–5.57 ms |
| 3840×2160 | 145.78–148.68 ms | 112.94–114.30 ms | 60.30–60.64 ms | 34.41–35.40 ms |

用 `--dual-4k-display-window-contracts <Host.exe> sustained-software` 复跑时，每轮两个窗口各提交 12 帧并核对末帧。每流解码 P95 从 157.27–168.32 ms 降至 75.22–77.26 ms。日志位于 `build/mstsc-sw-color-viewer` 和 `build/mstsc-sw-color-simd-comparison`。

并行舍入版有一轮位图提交 P95 约 285 ms。Viewer 随后单独记录后备缓冲等待 `bitmap_buffer_wait`、像素复制 `bitmap_buffer_copy` 和发布调度等待 `bitmap_publish_wait`。四轮补测中，8 条流的位图提交 P95 为 10.11–12.62 ms，复制 P95 为 9.62–10.12 ms。补测未复现此前的长尾，物理双屏持续负载仍待验证。日志位于 `build/mstsc-sw-color-submit-diagnostics`。

四像素路径在 SSE2 各通道中并行进行双边色度重建、BT.709 转换和 BGRA 写入。边缘及不足四个像素的尾部继续逐像素处理。三轮单路对照中，直接向量计算权重的 4K 解码 P95 为 34.41–35.40 ms，向量查表为 36.97–37.92 ms。三种尺寸的码流与 132 组宽高边界样本均与前版的像素摘要一致。双 4K 合成回环各交替三轮，每流解码 P95 从 75.03–77.98 ms 降至 51.15–52.75 ms。主窗软解、逐屏硬解故障回退和 38 项原生 GPU 视口契约通过。日志位于 `build/mstsc-sw-color-four-pixel`。

含四像素软解的 Windows x64 自包含角色包 `0.4.2-roles.20261207-075429.g4bd5942` 位于 `build/mstsc-four-pixel-color-roles`。两份 ZIP 的 SHA-256、解包清单的 1,495 个文件和两端的新版原生 DLL 均通过校验。从解包目录运行时，双 4K 软件解码 P95 为 56.51–56.63 ms。单屏硬解故障后只有该屏回到软件解码。4:2:0、4:4:4、RGB 刷新恢复三个同机 1440p 实屏用例也各通过 60 个测量帧。退出码和日志记录位于 `build/mstsc-four-pixel-color-role-verification`。物理双机与输入到发光测量仍待验收。

Viewer 的逐屏详细日志按流绑定记录成功解码帧数、分辨率，以及解码和呈现各自的 GPU 读回字节数。本机双 4K 回环中，纯 GPU 窗口两项读回均为 0。位图路径每屏硬解 12 帧累计读回 398,131,200 字节，即每帧 33,177,600 字节。软解读回为 0。注入硬解故障后，左屏软件流读回为 0，右屏仍报告 12 帧硬解读回。日志位于 `build/mstsc-display-readback-diagnostics`。[现场采集方式](../acceptance/PHYSICAL-ACCEPTANCE.md#mstsc-对齐双机复测)

逐屏软编按最近八次缩放和编码耗时独立调整该流的帧率上限，初始化耗时不计入样本。Host 的详细日志按显示器记录限帧变化。本机 GDI 采集从 2560×1440 缩放到 1280×720，八个连续关键帧均通过 TLS 解码，计算上限由请求的 144 FPS 降至 41 FPS。该上限来自编码耗时，实测呈现帧率和多路总 CPU 占用需另行测量。

Host 为每条独立流复用可取消的高精度帧等待，`display_media_metrics` 增加 `send_interval` 样本数和分位数。双 4K TLS 合成回环用相同的预编码帧按新、旧、新、旧、新顺序对照。每轮两路各发 12 帧、测 11 个发送间隔，30 FPS 配置下的 P95 从 47.76–48.26 ms 降至 33.80–33.99 ms。日志位于 `build/mstsc-independent-pacing-precise/independent-ab-*.txt`。同次本机单屏验收涵盖真实采集的全分辨率硬编、软编缩放、硬编初始化失败回退，以及原尺寸和缩放流的运行期软编回退。物理双屏采集和持续呈现仍待测。

逐屏硬编初始化失败时，Host 记录显示器和视频代次，并在同一独立流上尝试软件 H.264。`RelaxDesk.Smoke --independent-display-capture-hardware-fallback` 注入初始化故障后，使用本机 2560×1440 DXGI 采集，在已绑定的 TLS 流上发送并解码首个软件关键帧。

逐屏硬编在运行中失败时，Host 保留独立流的 TLS 绑定和媒体代次，以软件 H.264 关键帧继续发送，帧序号连续递增。`RelaxDesk.Smoke --independent-display-capture-runtime-fallback` 在本机 2560×1440 DXGI 采集路径发送首个硬编关键帧后注入故障，并用同一个软件解码器解码回退前后的两帧。

逐屏编码器在取得首帧后初始化，GPU 视频处理器由此获得真实的输入纹理尺寸。原先在采集前初始化时，2560×1440 DXGI 缩放至 1280×720 的硬编首帧会报尺寸变化。`RelaxDesk.Smoke --independent-display-capture-scaled-runtime-fallback` 验证修复后在同一 TLS 流中呈现 720p 硬编关键帧，以及注入故障后的 720p 软编关键帧。回退时 DXGI 读回计入采集耗时，编码器初始化与缩放计入编码耗时。

在获授权的本地 Windows 控制台运行 `scripts/verify.ps1 -Capture`，可执行上述逐屏实机检查。运行期回退两项要求主显示器支持 DXGI 采集及硬件 H.264 编码。显式使用 `-SkipPhysicalGraphics` 会跳过真实桌面检查。

一次完整解决方案构建后的四项逐屏实机检查均通过。要验收真实桌面经网络到 Viewer GPU 的路径，先在 Host 窗口启动密码共享，通过正常连接保存匹配的账号与已验证指纹，再运行 `scripts/verify.ps1 -Capture -CaptureHostAddress <IP> -CaptureHostPort <端口> -CaptureHostUser <用户名>`。Host 若显示授权提示，由操作者审批。也可单独运行 `RelaxDesk.Viewer.exe --remote-gpu-probe <IP> <端口> <用户名> tcp`。加 `-Quic` 会继续检查强制 UDP 和 Auto 恢复。未提供目标地址和账号时，脚本会报告跳过远程 GPU 验收，继续保留本机采集结果。

两项远端 GPU 渲染基准现沿用相同的密码和指纹入口。[基准采集方式](BENCHMARK-COLLECTION.md#remote-gpu-collection) 本机合成 Host 分别审批了强制 UDP 与 Auto 恢复请求。GPU 呈现分别为 540 帧及 213 帧，整帧读回均为 0 字节。Auto 用例注入首次 QUIC 附件失败，随后从首个呈现的 TCP 帧到首个呈现的 UDP 帧为 4.66 秒。物理双机仍待测量。

### P1-4 键盘归属

- Windows Viewer 的显示设置可选择本机、远程或仅全屏时远程。默认仅全屏，远程转发要求远程画面持有焦点且已获输入授权。
- `Ctrl+Alt+Home` 和 `Ctrl+Alt+Break` 用于控制本地会话。物理键盘验收见 [画面与输入](../ARCHITECTURE.md)。
- `--input-ui-contracts` 用合成按键检查全屏切换和焦点失效时的释放。切换前已转发的 Windows 键会补发一次释放，恢复后也不会转发该次按键剩余的重复或释放事件。已在本机按下的键保留在本机。
- 位图画面的 WPF 按键事件经过同一套组合键归属判断。回归用例向自有窗口发送「本机」模式下的 Windows 键按下和释放事件，确认事件留给本机处理、远程输入队列保持为空。旧构建会在按下事件冒泡时误入远程队列。复现和复测日志位于 `build/mstsc-bitmap-shortcut-routing`。

### P1-5 连接文件导入导出

- 从设备菜单导出 `.relaxdesk.json`，从设备库工具栏导入。格式版本为 1，保留设备名称、地址、连接偏好和可用的 Host 指纹。
- 导入时预览连接路径、主地址、指定直连地址、备用地址和目录别名，并输入直接从 Host 或管理员取得的 SHA-256 指纹。Viewer 用已核对的指纹验证后续的 TLS 连接。目录服务器的 TLS 策略取自导入电脑的本地配置。
- `--connection-file-ui-contracts <输出目录>` 操作实际 WPF 确认窗口并使用独立设备库，验证路径预览、指纹不符时拒绝、取消不入库，以及确认后保存设备但不继承凭据。

### P2（评估类，先测量再决定）

| 项 | 说明 |
| --- | --- |
| HDR 色调映射模式 | 已跑通本机 HDR 捕获，合成对照量化了白色亮度与高光级差的取舍。保留当前曲线，真实内容双机对照待测。[曲线评估](../../benchmarks/2026-12-06-hdr-tone-mapping.md) |
| HEVC / AV1 | 本机已对照 MFT 激活、同质量码率、逐帧编码时序及 D3D11VA 解码。在目标 0.8 和 1.2 Mbit/s 下，零 B 帧的 AV1 QSV 稳态编码包 P95 约 3 ms，默认帧结构约 243 ms。零 B 帧配置的亮度 PSNR 低 2.90–3.89 dB。双机链路、更多设备与发布授权待验证。[实测](../../benchmarks/2026-12-06-hevc-av1-office.md#逐帧送入常驻编码器) |
| 网络面 | Windows Host 和 Viewer 可为目录 HTTPS 与 Relay WSS 选择是否使用系统代理，默认使用。Viewer 按目录服务地址和 UUID 保存，更新后同步应用于关联设备的 Relay 别名。Host QUIC 媒体监听支持固定 UDP 端口和最多 32 个端口的连续范围。已用实际发送端分片数评估 900 与 1200 字节预算，保留协商预算，暂缓整帧 FEC。本机加密 UDP 回环完成 CUBIC 和 BBR 各三轮弱网对照。64 KiB 丢包场景中，BBR 每轮完整帧由 6 增至 22–23，但有一轮无注入丢包时的 P95 达 277.66 ms。当前继续采用默认 CUBIC，实际链路和 DSCP/QoS 待验收。[分片与 FEC 模型](../BENCHMARKS.md#quic-video-fragmentation-and-single-parity-fec-model) · [拥塞算法对照](../BENCHMARKS.md#cubic-and-bbr-under-loopback-impairment) |
| 诊断 | Viewer 的连接信息可导出会话统计、系统版本、编解码器能力及当前会话的白名单事件。全屏工具栏菜单可开启「显示实时连接统计」，持续显示 FPS、应用层码率、传输方式和控制 RTT。默认关闭，按会话启用。Windows Host 与 Viewer 可选择关闭、标准或详细文件日志。详细级别增加指针与媒体采样，部分采样在下次连接时启用。Host 默认标准，Viewer 默认关闭 |
| Host 隐私 | 已支持空闲与会话时长超时。已评估候选 Windows API，黑屏共享和阻止本地输入暂缓，见 §7 |

部署时可在启动 Host 界面前设置 `RELAXDESK_QUIC_PORT_RANGE`，例如 `48201` 或 `48201-48208`。默认由系统分配。指定范围后，QUIC 媒体监听从低到高尝试，端口全部占用时 Auto 模式仍可走 TCP。范围只约束 Host QUIC 媒体监听，ICE 和其他连接仍按各自的端口机制运行。可用 Host 的 `--quic-port-range-contract` 验证原生监听。

可用 `RELAXDESK_QUIC_DSCP` 为 Host 发送的 QUIC 媒体连接设置 0–63 的 DSCP，未设置时沿用系统默认。此设置对该 QUIC 连接的全部出站包生效，包含复用的可靠流。MsQuic 拒绝设置时记录诊断并继续会话。回环已验证运行时回读，实际网卡出包、网络设备保留标记及 QoS 收益待联网验证。

## 5. 媒体配置模型：从"能力位"到"受策略约束的配置"

### 5.1 请求值与生效值

- `VideoSettings` 包含帧率、码率、代次和可选的分辨率上限。Host 可按策略降低请求上限，并用 `VideoLimits` 标明改变的字段。Windows 和 Android 在采用生效配置前共同校验请求序号、代次、各字段上限和策略标志。[画质状态模型](../../src/RelaxDesk.Core/Media/VideoSettings.cs)
- 编码器、码控、GOP 和 QP 通过独立的 `VideoProfile` 在握手中请求。Viewer 根据当前帧和 Host 编码诊断显示实际路径、运行时限制和回退原因。[编码偏好](../../src/RelaxDesk.Core/Media/VideoProfile.cs)

### 5.2 线上模型

| 字段或消息 | 用法 |
| --- | --- |
| `VideoVersion` | 当前为 5。Host 和两端 Viewer 使用相同版本，握手版本不匹配时提示更新两端 |
| `VideoSettings` | `FramesPerSecond` 为 5–144，`Bitrate` 为 100,000–100,000,000 bit/s，`Generation` 为 1–1,000,000，`MaximumHeight` 可为 720、1080、1440、2160 或省略 |
| `VideoProfile` | 握手时独立发送。`Encoder` 可选自动、优先硬件或仅软件，`RateControl` 可选自动、CBR、受限 VBR 或 CQ。`GopSeconds` 为 0（默认）或 1–10，`QualityQp` 为 0（自动）或 CQ 下的 1–51 |
| `Capabilities` | 握手中提交编解码能力，Host 回送已协商的格式 |
| `video-settings-v4` | Viewer 提交控制消息序号、当前代次和请求设置 |
| `video-settings-state-v4` | Host 回送原请求序号、下一代生效设置和 `VideoLimits` |
| `video-settings-fallback-v4` | Host 回送生效设置和运行期编码器回退原因。若回退完成了待确认请求，沿用请求序号，否则序号为 0 |

画质请求和状态消息均携带 `VideoVersion=5`。`VideoLimits` 表示 Host 策略对帧率、码率和分辨率字段的限制。实际限帧、码率调度、码控和 GOP 由 `video-encoder-status-v1` 报告。

### 5.3 协商与夹取流程

1. Viewer 在握手中提交第 1 代配置。Host 应用本机策略，在批准消息中返回生效设置。省略请求时采用 30 FPS、8 Mbit/s 和原分辨率，再应用策略。
2. 会话内每次处理一项配置请求。Host 只提交编码线程采用的待确认配置，并用原序号应答。Viewer 在收到并验证应答后接收新代次，等首帧呈现和冷却结束后才允许下一次变更。关键帧提前到达时，Viewer 丢弃该帧并在确认后请求补发。
3. 运行期编码器失败时，Host 递增代次并发布回退原因。与独立回退交错的请求由 Host 在后续代次确认。合并完成的请求仍须通过与普通应答一致的上限和策略标志校验。

配置协议 v4 允许连接请求携带第 1 代帧率、码率和分辨率上限。Host 用策略夹取并在审批中回送生效值。未提供设置时采用默认值。`RelaxDesk.Smoke <Host.dll> --video-settings initial-policy` 验证 60 FPS、12 Mbit/s、2160p 的请求被限制到 15 FPS、2 Mbit/s、720p，首代画面以 1280×720 解码。Windows 与 Android Viewer 在握手中提交保存值或自动画质的起始档位，并直接采用 Host 回送的配置。WPF 的 `remember`、`video-policy` 和 `experience-preset` 覆盖第 1 代画面。Android 契约验证了夹取后无需重复提交，以及握手期间的新设置在首帧呈现后发出。Android 真机仍待验证。

当前协议另在 Android API 36 x86_64 模拟器上通过 MediaCodec 回环验收。实际 APK 经密码、固定证书和 Host 审批连接，呈现 1280×720 首帧。画质对话框显示初始 15 FPS 和 2 Mbit/s 目标，随后确认同一会话的 10 FPS 新代次。运行方式见 [Android Viewer 构建与验收](../guides/ANDROID-VIEWER.md#从源码构建)。

同一模拟器用 `--encoder-fallback-host` 验证 Windows Host 注入硬编故障后主动发布第 2 代软件 H.264。Android 的 MediaCodec 在原会话呈现回退画面，画质对话框显示硬件编码故障原因。真机 MediaCodec 驱动仍待复测。

按会话内上限校验提交 `e7b3b98` 重新构建 x64 APK 后，两条用例在本机 API 36 模拟器上通过。MediaCodec 呈现了 1280×720 首帧，Host 策略将初始目标限制为 15 FPS 和 2 Mbit/s，之后原会话确认 10 FPS。硬编故障用例也在原会话呈现软件 H.264，并在 Android 画质对话框显示回退原因。首轮用例在关闭统计浮层时超时，采集布局并复跑后完成。日志位于 `build/mstsc-video-grant-avd`。

Viewer 校验明确提交的初始上限和对应的策略原因位。`RelaxDesk.Tests --unified-session` 通过 TLS 验证码率超出请求或降低码率却漏报原因时，Viewer 在建立媒体和附件通道前终止会话。

会话内确认沿用同一套上限检查。普通确认与合并待确认请求的编码回退均校验实际帧率、码率、分辨率上限和对应的 `VideoLimits`，未经协商的缩放也会被拒绝。契约验证模型在收到错误确认后保留原代次，并继续拒绝新代次媒体。Release 构建通过 265 项画质与自动画质检查、42 项 TLS 会话契约、43 项 Android 画质契约和 33 项 WPF 自动画质检查。WPF 回环另验证 Host 策略、双 4K 三路码率分配、待确认请求的编码器回退、CQ 预算回退、GPU 最小化恢复和 FFmpeg 4:4:4 回退。日志位于 `build/mstsc-video-grant` 和 `build/mstsc-video-grant-android`。

运行期回退使用 `video-settings-fallback-v4` 消息。已应用的待确认请求通过这条消息携带原请求序号，和回退后的关键帧一起完成。主动回退的序号为零。若请求在主动回退期间到达，Host 在下一代处理该请求，Viewer 继续等待其应答。媒体先到时丢弃未确认代次的帧，收到回退状态后请求关键帧。

配置协议 v5 将 CQ 超出码率预算转 CBR 纳入同一回退流程。WPF 的 `video-quality-budget` 验证实时码率请求与回退一起完成。`video-quality-initial-budget` 验证初始预算不足时，Host 主动发布第 2 代 CBR。新画面呈现后，Viewer 显示一次临时提示，收起后仍可在工具栏查看原因。

`video-quality-budget-rgb` 在本机 TLS 回环中先呈现 CQ，随后降低码率并注入 CBR 初始化失败。该用例验证 Viewer 在原会话呈现第 2 代 RGB，并在工具栏及会话提示中显示实际回退路径。

`video-quality-budget-rgb-auto` 从 QUIC UDP 开始，连续故障后生成超过 UDP 帧大小上限的 2560×1440 RGB 帧。Host 在 TCP 备用通道上按 RGB 写入进度和总时限发送，Viewer 在同一会话呈现第 2 代 RGB。

Viewer 收到已校验的 TCP RGB 帧头后，帧体读取使用 2 秒无进展和 20 秒总时限。此时 Auto 可以继续接收已经开始的 RGB 首帧，即使超过通常的 5 秒回退等待。`RelaxDesk.Tests --slow-rgb-fallback` 验证持续有进展的首帧可以完成，停止进展时按可重连的传输故障结束。

Windows Viewer 会话工具栏及 Android Viewer 的统计浮层和视频设置都显示最近一次已呈现的运行期回退原因。Windows 工具栏用例验证编码器诊断迟到时仍能显示该原因。Android 契约覆盖收到状态、收到旧帧、呈现新代次三个阶段，提示在新代次呈现后出现。

`--video-settings-contracts <Host.dll> h264-444-runtime-fallback` 使用实际 FFmpeg 编解码呈现初始 4:4:4 帧。第 15 个编码帧之后终止测试 Host 启动的 FFmpeg 编码子进程，验证下一帧的管道故障会触发回退。Viewer 呈现代次 2 的 4:2:0，显示回退原因并正常断开。此用例也纳入角色 ZIP 的 `-VerifyMstscVideo` 验收。

`--video-settings-contracts <Host.dll> h264-444-decoder-restart` 终止 Viewer 的 FFmpeg 解码子进程，验证管道提前关闭后，Viewer 只为当前完整帧重启并重试一次，在原会话和代次继续呈现 4:4:4。

`--physical-444-decoder-restart` 在本机 2560×1440 HDR 桌面启用 Windows Graphics Capture 和 scRGB 转 SDR，使用真实编码、解码和 WPF 位图提交。第二次实测的重试帧解码耗时 68.76 ms，之后再呈现 14 帧。30 个测量帧的循环速率为 23.39 FPS，常规运行同样测量 30 帧，速率为 24.02 FPS。该入口只在内存处理画面，未使用网络，也未测量屏幕实际发光时刻。

### 5.4 夹取与回退矩阵

| 请求 | 能力/策略不满足时 | 结果 |
| --- | --- | --- |
| 硬件编码 | 无硬件 MFT / 驱动初始化失败 | 可用时改用软件编码，编码诊断报告 `HardwareUnavailable` |
| 仅软件 | 策略允许 | 软件编码；若 CPU 预算不足，自动限制 FPS/分辨率 |
| H.264 4:4:4 | 无可用 FFmpeg 或 Host 禁用 | 协商 H.264 4:2:0，策略禁用时编码诊断报告 `StandardChroma` |
| RGB 无损 | Host 禁用 | 仅请求 RGB 时按画质策略拒绝连接 |
| 码率 100 Mbit/s | 策略上限 20 Mbit/s | 生效值为 20 Mbit/s，状态标有 `VideoPolicyLimits.Bitrate` |
| 144 FPS | Host 策略上限 60 FPS | 生效值为 60 FPS，状态标有 `VideoPolicyLimits.FrameRate` |
| 质量模式 | MFT 不支持 CQ | 尝试 CBR，编码诊断报告 `RateControlAdjusted` 和实际模式 |

完成媒体格式协商后，Host 重新读取 CQ 或峰值 VBR 设置。读取结果不再匹配时，在同一个 MFT 上尝试设定并确认 CBR。原生探针 `RelaxDesk.NativeProbe.exe --encoder-quality-fallback` 模拟格式协商后无法确认 CQ，验证微软软件 MFT 回读 CBR 和 2 Mbit/s，并编码出关键帧。真实驱动导致设置丢失的场景仍待复测。

`RelaxDesk.NativeProbe.exe --encoder-gop-fallback` 在微软软件 MFT 完成格式协商后将请求的 60 帧 GOP 改为 61，验证回退到默认 90 帧、回读确认且能编码关键帧。

所有降级都必须在 Viewer 可见，不能静默。

当 H.264 4:2:0 的当前码率预算不足以维持协商的帧率上限时，Windows 工具栏显示生效上限及限帧原因。`video-policy` 回环验证协商设置仍为 15 FPS，码率降至 100 kbit/s 时工具栏显示 6 FPS，恢复到 2 Mbit/s 后显示 15 FPS 并清除提示。4:4:4 CRF 和 RGB 无损使用各自的编码路径，保存的 H.264 码率不限制它们的出帧。`h264-444-low-bitrate` 和 `deflate-low-bitrate` 验证保存 100 kbit/s 时两者仍有 30 FPS 的上限。

`RelaxDesk.Smoke <Host.dll> --quic-bitrate-pacing` 在真实 QUIC 回环数据报上注入丢包。协商为 48 FPS、800 kbit/s 时，编码器目标降至 600 kbit/s，TLS 诊断报第 1 代的生效上限为 37 FPS。停止丢包后，目标恢复至 680 kbit/s，上限升至 42 FPS。媒体未离开 UDP，这些值是编码上限，双机链路的呈现帧率仍待测量。

`--quic-delayed-bitrate-pacing` 在同一真实 QUIC 回环中给 Host → Viewer 的 UDP 数据报额外加 60 ms，连接建立后每四个下行包丢弃一个。该轮测得 QUIC RTT 为 68.40 ms，无额外队列溢出。编码器从协商的 800 kbit/s、48 FPS 降到 600 kbit/s、37 FPS。保留延时并停止丢包后，恢复到 680 kbit/s、42 FPS，媒体持续走 UDP，TLS 控制仍可往返。无延时对照得到同样的限帧变化，RTT 为 4.45 ms。该回环只处理 UDP 媒体方向，双机 A/B/C 仍按正式矩阵验收。

### 5.5 参数到 Media Foundation 的映射

| 配置 | MF 属性/接口 | 现状/备注 |
| --- | --- | --- |
| 码控模式 | `CODECAPI_AVEncCommonRateControlMode` | 默认 CBR，支持时应用峰值受限 VBR 或恒定质量 |
| 质量等级 | H.264 QP | 恒定质量模式应用并回读 QP |
| 目标码率 | `CODECAPI_AVEncCommonMeanBitRate` | 运行时通过 `rd_encoder_set_bitrate` 调整 |
| 峰值码率 | `CODECAPI_AVEncCommonMaxBitRate` | 峰值受限 VBR 设置并回读上限 |
| GOP | `CODECAPI_AVEncMPVGOPSize` | 默认 3 秒且不超过 300 帧。自定义设置被拒绝或格式协商后的回读不匹配时，尝试默认值，并上报实际回读 |
| B 帧 | `CODECAPI_AVEncMPVDefaultBPictureCount` | 现在固定 0 |
| 低延迟 | `CODECAPI_AVLowLatencyMode` | 现在固定开启 |
| profile | `MF_MT_MPEG2_PROFILE`（High/Main） | 现在 High 优先、失败回落 Main |
| 强制关键帧 | `CODECAPI_AVEncVideoForceKeyFrame` | 已有 |
| slice 大小 | `CODECAPI_AVEncSliceControlMode/Size` | 软件和 Intel MFT 已实测，等待能受益的传输路径 |

## 6. Windows Viewer 体验档位

档位写入帧率、码率、分辨率上限和编码、解码与渲染偏好。自动画质在运行时使用这些上限。手动修改档位参数会转为「自定义」。[档位映射](../../src/RelaxDesk.Windows/Connection/VideoExperiencePresets.cs)

| 档位 | 编码 | 编码器 | H.264 4:2:0 码控 | 帧率 | 目标码率 | 分辨率上限 | 自动画质与呈现 |
| --- | --- | --- | --- | --- | --- | --- | --- |
| 办公（默认） | H.264 4:2:0 | 自动 | 自动 | 30 | 8 Mbit/s | 原分辨率 | 自动画质开启，GPU 呈现 |
| 文字清晰 | H.264 4:4:4，缺少可用的 FFmpeg 时用 4:2:0 | 自动 | 自动 | 30 | 16 Mbit/s | 原分辨率 | 自动画质关闭，位图呈现 |
| 视频流畅 | H.264 4:2:0 | 优先硬件 | 峰值受限 VBR | 60 | 30 Mbit/s | 原分辨率 | 自动画质关闭，GPU 呈现 |
| 省流 / 弱网 | H.264 4:2:0 | 自动 | 自动 | 15 | 2 Mbit/s | 720p | 自动画质开启，GPU 呈现 |
| 兼容模式 | H.264 4:2:0 | 仅软件 | CBR | 30 | 6 Mbit/s | 1080p | 自动画质关闭，软件解码与位图呈现 |

文字清晰档位的码率值用于 4:2:0；4:4:4 使用 FFmpeg 的 CRF。档位保留已选的垂直同步和缩放过滤偏好。

## 7. Host 侧策略

Host 的视频设置可限制连接端请求。媒体会话在 Host 进程中读取当前用户的本地策略，并在 Viewer 回显生效值。

| 项 | 默认 | 说明 |
| --- | --- | --- |
| 最大帧率 / 最大码率 / 最高分辨率 | 不限 / 不限 / 原分辨率 | 夹取连接端请求，回显原因 |
| 允许的编码器 | 自动（硬件优先） | 可强制软件（驱动有问题的主机） |
| 允许的编码族 | 4:2:0 + 4:4:4 + 无损 | 可关闭 4:4:4（依赖外部 FFmpeg，不希望被调用） |
| 隐私 | 暂缓 | 黑屏和暂停本地输入须由 Host 当次会话单独批准，并保留本机撤销与恢复路径 |
| 超时/并发 | 已支持单个获批连接的时长上限和输入空闲断开 | 在 Host 设置的「会话超时」中保存 0–1440 分钟，0 表示关闭，重新启动共享生效。环境变量 `RELAXDESK_MAX_SESSION_MINUTES` 和 `RELAXDESK_IDLE_SESSION_MINUTES` 优先于各自的已保存值。从最终批准开始计时。Host 接受普通远程输入或成功转交输入给系统工作进程时重置空闲计时。媒体、心跳、文件传输和本地输入均不重置空闲计时。到期时 Host 发送对应原因并清理会话，Windows 和 Android Viewer 显示原因且不自动重连。两种到期均通过本机实屏回环验证。[本机实屏会话期限](../acceptance/PHYSICAL-ACCEPTANCE.md#本机实屏会话期限) |

注意：能力范围（剪贴板/文件/音频/麦克风）**不设开关**，一次审批后全部提供（见 §2）。

这些策略必须落在 Host 进程（无 UI 依赖的核心），UI 只是配置入口，测试可以直接验证夹取逻辑。

### Host 隐私候选评估

[#19](https://github.com/nanaminato/RelaxDesk/issues/19) 的目标是物理输入控制、隐私屏和虚拟显示器。临时仅观看属于目标外。

Host 开始共享时尝试在当前 Windows 桌面注册 `Ctrl+Alt+Shift+Esc`。注册成功时，「停止共享」按钮的提示会显示快捷键。按下后执行与按钮同一套停止流程，撤销当前连接并取消自动恢复。系统拒绝注册时，继续使用「停止共享」按钮。

在已解锁的物理控制台进行普通共享时，Host 可发起「暂停本机键鼠」。确认对话框后须在十秒内按 Host 键盘的 F11，其余键和鼠标按钮须先释放。普通桌面消息路径的本机键鼠输入最多暂停 60 秒，Windows 标明为注入的输入继续通过。Host 实体 F12 解除暂停并停止共享。超时、会话结束、锁屏、桌面切换或退出会释放钩子，自动重连不会重新启用暂停。该模式需要在 Windows Home 实机按实体键验证，含远端输入、F12、超时、锁屏、断开和关闭 Host。

可在普通权限的交互控制台运行 `RelaxDesk.HostShell.exe --local-input-console-lab <新日志路径>` 验证 Windows 钩子。先点测试窗口并按 F8 记录基线。按 F9，再按 F11 启用屏蔽。窗口会通过 Host 的输入注入路径送入 F7，日志应记录 F7；此时再次按 F8 并点击窗口，日志应没有这两项。按 F12 后再次按 F8 并点击，日志应记录两项恢复输入。也可省略 F12，等待 60 秒验证超时恢复。虚拟机控制台复测时应在 VMware 窗口内操作。

2026-12-08 在 Windows 11 Home 的 VMware 控制台完成两轮人工输入验收。F11 屏蔽期间，来宾测试窗口未收到本机 F8 和点击，仍收到 Host 输入注入路径发送的 F7。F12 和 60 秒到期后，来宾重新收到 F8 和点击。

Host 可以创建会话专用虚拟显示器并单独共享。隐私共享在 Viewer 获批并开始出画后，才将 Windows 切换为仅虚拟输出。结束时恢复原显示拓扑。驱动构建、签名、安装与实机验收见 [虚拟显示器与隐私共享](../guides/VIRTUAL-DISPLAY.md)。

- **本机隐私屏。** 使用间接显示驱动和临时显示拓扑切换。实机需要同时观察各物理输出、远端虚拟屏画面和异常退出后的恢复。[间接显示驱动](https://learn.microsoft.com/en-us/windows-hardware/drivers/display/indirect-display-driver-model-overview)
- **暂停本地键鼠。** 有时限的 Host 界面钩子覆盖当前普通交互桌面的键鼠消息路径；它不参与系统安全桌面或驱动级输入过滤。[键盘钩子](https://learn.microsoft.com/windows/win32/winmsg/lowlevelkeyboardproc) · [鼠标钩子](https://learn.microsoft.com/windows/win32/winmsg/lowlevelmouseproc)
- **会话约束。** 首次连接批准、受信任设备和 TOTP 沿用原有授权流程。隐私共享需由本机为当前会话单独确认。结束、锁屏或退出后释放会话资源，重新开启需再次确认。
- **已验证的现有路径。** `--session-access` 的合成 TLS 回环验证断开及输入工作进程失效后释放已按住的输入，并要求重新批准。`--session-unavailable` 的五组回环验证锁屏、会话变更和桌面暂停超时后的终止通知及原生资源归零。另通过 12 项工作进程重启检查。日志在 `build/mstsc-privacy-assessment`。物理遮挡、物理键鼠阻止及恢复仍需现场验证。

## 8. UI 信息架构

- **连接属性 → 画面**：体验档位、分辨率上限、编码和解码偏好。高级设置包含码控、GOP 和质量。
- **会话菜单 → 画质**：档位、编码器（显示实际 MFT 名称）、分辨率、自动质量、统计入口；降级时在"画质"标题上加一次提示。
- **设置 → 高级（全局默认）**：与连接属性相同的字段，作为新设备的默认值。
- **Host → 共享策略**：§7 的表格。
- **状态反馈**：会话菜单 tooltip 显示完整路径，例如 `H.264 4:2:0 · 硬件（NVIDIA H.264 Encoder MFT）· 8 Mbit/s · 30 FPS`。

## 9. 实施顺序与验收

| 阶段 | 内容 | 验收 |
| --- | --- | --- |
| PR1 | `VideoProfile` 协议、Host 夹取、默认等价现有行为（全 Auto） | `RelaxDesk.Tests --video-settings` 覆盖协议、策略与自动画质；`--video-settings-contracts <Host.dll> h264` 验证默认连接与配置切换；`encoder-runtime-fallback` 验证 Host 主动回退；`encoder-pending-fallback` 注入待确认期间的硬件编码故障，验证请求码率在软件关键帧呈现后生效，且 Viewer 显示回退原因 |
| PR2 | Viewer 档位 + 编码器/解码选择 + 实际路径显示 | 契约测试覆盖档位映射与持久化；手工验证菜单同步 |
| PR3 | Host 策略页 + 编码器能力探测 + 原因码展示 | `test-software` 端到端；双机 A/B（软/硬编）记录文字清晰度与 CPU/GPU |
| PR4 | 码控/GOP/质量高级项 + 解码/渲染策略 | 基准对比（同负载、同码率），确认无回归 |
| PR5 | 键盘归属、连接文件导入导出 | 输入/授权回归；导入导出不泄露信任材料 |

自动化入口：

- 单元/契约：`dotnet run --project src/RelaxDesk.Tests -c Release`，以及 Viewer 的 `--video-settings-contracts`、`--automatic-quality-contracts`、`--render-smoke`。
- `-VerifyMstscVideo` 将 PR1 的默认 H.264 代次切换、位图运行期硬编回退及待确认期间的硬编回退纳入解包验收。待确认用例验证软件关键帧呈现后生效的 6 Mbit/s 请求和回退原因。验收同时检查已知 Host 上限下自动调档不会发起无效请求。
- Host 编码策略：`--video-settings-contracts <Host.dll> host-encoder-policy`、`host-444-policy`、`host-rgb-policy`。运行 `host-444-policy` 时让 Viewer 提供可用的 FFmpeg，确保它实际请求 4:4:4，再验证 Host 策略裁决。
- 档位和编码器验收：`--video-settings-contracts <Host.dll> experience-preset`、`software-encode`、`software-decode`、`video-rate-control`、`video-gop` 均在本机通过。峰值 VBR 在调整码率前后均获 MFT 确认，30 FPS 下 2 秒 GOP 回读为 60 帧。
- `--video-settings-contracts <Host.dll> software-encode-budget` 在合成软件编码路径的前 24 帧中每帧增加 60 ms 工作延时。回环中协商目标保持 30 FPS，Viewer 显示当前有效上限降到 9–10 FPS，并说明限帧原因。注入结束后恢复到 30 FPS，提示清除，配置代次保持不变。真实低端设备的 CPU 占用和分辨率调度仍待验证。
- `--video-settings-contracts <Host.dll> software-resolution-budget` 用 2560×1440 合成源和持续的 60 ms 编码延时验证完整降档。Viewer 从稳定呈现 1920×1080 到首次呈现 1280×720 耗时 13.80 秒，包含自动画质观察窗口，并保留原目标码率和帧率。物理设备收益仍需单独测量。
- 分辨率上限：`--video-settings-contracts <Host.dll> video-policy` 验证 Host 始终将该用例的输出限制在 720p。WPF 窗口从 600×500 调整到 860×640 后实际视口改变，输入中心仍映射到画面中心，媒体配置代次未变。随后提交 2160p 请求，Viewer 等新代次画面呈现并显示 720p 限制。
- 在 Windows Viewer 的会话画质菜单选择「分辨率 → 随窗口调整分辨率」。支持缩放的会话按物理像素计算可见区域，窗口停止变化约 400 ms 后再请求 720p、1080p、1440p、2160p 或原画上限。手动上限、自动画质和 Host 策略继续约束生效值。该选项仅在当前会话启用，关闭后恢复原配置。`--video-settings-contracts <Host.dll> window-resolution` 验证缩放请求和对应代次的呈现确认。
- 上述回环用例的合成源为 2560×1440。已核对 WPF 呈现的位图依次为 2560×1440、1280×720、1920×1080 和 2560×1440。物理双机的尺寸切换与延迟仍需验收。
- 关闭窗口跟随后解除窗口上限，并保留当前帧率、码率与自动画质分辨率目标。同一窗口高度档位内的后续缩放不会重复提交配置。
- Host 上限已确认时，切换窗口高度档位或关闭跟随也会跳过生效值相同的请求。720p 上限回环中，放大窗口跨档和关闭跟随都维持原代次，随后显式调档仍收到 Host 的限制原因。位图和 GPU 用例继续验证能改变生效值的窗口切换。日志位于 `build/mstsc-window-host-ceiling`。
- 三轮本机回环从操作计时到新代次位图呈现，启用跟随至 720p 为 800.6–832.1 ms，放大至 1080p 为 801.5–841.0 ms，关闭跟随至原始尺寸为 435.5–445.4 ms。前两项包含 400 ms 窗口防抖。夹具以 20 ms 间隔观察呈现状态，每次操作前等待上一代次冷却结束。该计时覆盖 WPF 提交，物理屏幕显示延迟需用外部仪器单独测量。
- 另三轮将配置确认与呈现分开观察。关闭跟随后，操作至 Viewer 读到新代次为 307.0–327.3 ms，确认至位图呈现为 123.2–133.3 ms。启用跟随和放大窗口时，确认至呈现分别为 101.9–122.8 ms 和 102.6–122.9 ms。确认前包含 Host 生成新代次的可用关键帧，夹具的轮询精度仍为 20 ms。
- Host 的 `video_settings` 日志记录进入配置应用至首个可用关键帧的耗时、其中的 MFT 初始化时间和尝试次数。本机三次切换均一次生成关键帧，应用至关键帧为 270.39–271.62 ms，其中 MFT 初始化占 213.58–216.89 ms。
- 策略夹取后帧率、分辨率和码率均与当前配置相同的请求，现在复用 MFT 并为新代次生成关键帧。720p 策略用例中，两次配置应用至关键帧的耗时从 275.97–290.76 ms 降至 77.44–78.33 ms，MFT 初始化记录为 0 ms。改变实际编码尺寸的用例仍通过，且会按新尺寸创建编码器。
- 当分辨率上限变更但计算出的编码尺寸相同，也可复用 MFT。本机 2560×1440 合成源从原画切到 1440p 上限时，Host 到关键帧耗时 43.67 ms，MFT 初始化为 0 ms，Viewer 在 224.9 ms 后确认新代次并呈现同尺寸位图。
- 显式刷新（包括配置切换所需的关键帧）现在先查询已到达的新帧，再使用仍有效的缓存画面。本机静止 HDR 实屏取帧阶段 P50 从 107.474 ms 降至 0.205 ms。此测量从采集路径开始，配置确认和呈现耗时需另测。[实屏刷新对照](../guides/RGB-LOSSLESS-SETTINGS.md)
- 为缩短 Host 检查刷新和配置请求前的等待，主画面常规原生采集的等待参数降到 16 ms。本机静止 HDR 实屏的单次采集循环等待 P95 从约 111 ms 降到约 32 ms，采集探针 CPU 占单逻辑核心最高 1.30%。[静止采集对照](../guides/RGB-LOSSLESS-SETTINGS.md)
- `--remote-gpu-probe <IP> <端口> <用户名> tcp-settings` 可用已保存的密码和已验证指纹测量同尺寸码率变更从请求到 GPU 呈现提交的时间。`gpu-static-settings` 合成回环已验证静止期零新帧、第 2 代仍为 1640×640，GPU 提交无整帧读回。本机一次样本为 249.99 ms，Host 的 Intel Quick Sync 路径因运行期码率更新未生效而重建编码器。物理双机结果待采集。[实屏计时入口](BENCHMARK-COLLECTION.md#remote-gpu-collection)
- 同尺寸码率切换触发重建时，`video_settings` 的 `mft_init_ms` 计入新编码器构建，`adaptive_bitrate` 另列旧编码器释放时间。1640×640 静止合成回环三次将 Intel Quick Sync 的目标从 8 降到 4 Mbit/s。构建耗时 172.54–189.00 ms，释放耗时 10.11–23.80 ms，请求到 GPU 提交耗时 207.77–226.92 ms。软件峰值 VBR 两轮对照均确认切换到 2 Mbit/s 后仍为峰值 VBR，构建耗时 153.09–167.34 ms。策略夹取后配置保持不变的第 2 代仍报告 0 ms。
- 码率重建后，Host 先把新关键帧交给发送队列，再由采集线程释放旧编码器。交替执行六对 1640×640 静止合成 TLS 回环，8→4 Mbit/s 的请求到 GPU 提交中位数从 238.41 降至 198.82 ms。Host 应用配置至关键帧中位数从 220.52 降至 178.71 ms，扣除各轮新编码器构建耗时后的中位数从 36.97 降至 9.02 ms。另用同一 2560×1440 HDR 实屏采集设备在进程内运行六对替换，12 张关键帧均可解码，构建完成到关键帧中位数从 27.61 降至 5.56 ms。两组测试均确认清理后原生资源为零。实屏双机仍待测量。
- `--codec-runtime-bitrate hardware|software` 使用 1280×720、30 FPS 的动态块图案，分别测量 8 Mbit/s、原地请求 2 Mbit/s、以及新建 2 Mbit/s 编码器三种情况。每种情况预热并采样各 90 帧，输出参数读回与实际码流字节数。本机 Intel Quick Sync 原地更新后仍读回 8 Mbit/s，采样码率为 8.00 Mbit/s，新建对照达到 2.14 Mbit/s。另在独立试验构建中更新 `MF_MT_AVG_BITRATE`，尽管媒体类型读回 2 Mbit/s，实际输出仍为 8.00 Mbit/s。微软软件 MFT 的原地更新将同一负载的采样码率从 8.01 降至 3.30 Mbit/s。保留现有的原地更新与失败重建逻辑。[Microsoft H.264 编码器属性](https://learn.microsoft.com/windows/win32/medfound/h-264-video-encoder)
- Viewer 的连接统计诊断 ZIP 在 `pipeline.stages` 中记录位图路径每个视频代次首个呈现的 H.264 帧解码耗时，指标名为 `decode_h264_generation_start`。旧版在每个配置代次重建解码器，计时包含初始化。早期分辨率切换回环的五代 P50/P95 为 5.37/11.42 ms。该指标不含排队和位图提交。
- `--video-settings-contracts <Host.dll> window-resolution-gpu` 使用同一合成源，通过 GPU 验证 1440p、720p、1080p 和返回 1440p 的呈现尺寸，整帧 CPU 读回为零。本机五个代次的 `decode_h264_gpu_generation_start` 为 P50 70.19 ms、最大值 77.23 ms，计时包含生成该 GPU 帧的解码调用和该次调用中的解码器初始化。四次切换自确认至 Viewer 观察到呈现约 1.03–1.08 秒。实屏显示耗时与 GPU 路径多出的等待尚未分解。
- H.264 同一显示拓扑、尺寸和 Host 软硬编路径中的配置代次变更会先刷新 MFT，再提交新代次关键帧。刷新或首帧解码失败时重建解码器并重试该帧。[Media Foundation 刷新行为](https://learn.microsoft.com/en-us/windows/win32/medfound/mft-message-command-flush)
- 本机两轮 2560×1440 回环各执行四次同尺寸目标码率切换，冷热合计五个解码样本。GPU 首帧解码 P50 从 67.57–68.60 ms 降到 0.35–0.37 ms。软件解码位图路径为 71.55–71.62 ms 到 68.57–69.37 ms。两条路径均确认四次复用，并以 `decode_h264_generation_reuse` 单独记录耗时。GPU 四个复用样本的 P95 为 0.49–0.52 ms。用 `--video-settings-contracts <Host.dll> same-size-decoder-gpu` 或 `same-size-decoder-bitmap` 复跑。
- 同尺寸切换复用 GPU 解码器时，Viewer 也保留同一 D3D11 交换链。两轮 2560×1440 回环中，每轮五个代次的交换链创建次数从 5 次降到 1 次，首帧从接收到提交的 P50 从 9.06–9.60 ms 降到 0.81–0.87 ms。每轮均包含首次冷启动。GPU 用例确认五个代次均呈现，整帧读回为零。分辨率切换、最小化恢复和硬编回退继续通过。该计时为 Viewer 内部提交耗时，物理屏幕发光及双机链路仍待测量。
- 后续分段复测中，五个代次的首次 GPU 绘制 P50 为 988.28 ms，交换链初始化 P50 为 1.54 ms，Present 调用 P50 为 0.87 ms。第一张关键帧已在确认前后到达。首次绘制包含缓冲区调整、着色器准备和实际绘制，仍需对照隔离其中各项成本。
- NV12 视频顶点和像素着色器字节码改为进程内编译一次。对照复测中，五个代次的首次绘制 P50 降至 11.02 ms，首次冷编译仍用 965.70 ms。四次配置确认至呈现为 81.1–101.6 ms，原生视口像素和双 4K GPU 窗口回归均通过。
- 原生构建现在用 Windows SDK 的 `fxc` 预编译并嵌入 NV12 视频着色器。新版进程的五个代次首次绘制 P50 为 11.18 ms、最大值为 11.64 ms，最大值从进程内缓存版的 965.70 ms 降低。原生视口像素和 GPU 窗口分辨率切换回归均通过。
- 光标合成的着色器也改为构建时编译。本机复测五个代次的首次绘制 P50 为 5.87 ms、最大值为 6.04 ms。39 项原生 GPU 视口契约覆盖光标取样像素，GPU 窗口分辨率切换仍保持零整帧 CPU 读回。
- 若新代次的 GPU 帧首次提交未成功，随后重绘成功也会完成配置确认和视口更新。回环夹具将 720p 代次的直接提交全部延后到重绘，确认设置仍可完成、后续代次可继续切换。双 4K GPU 窗口回归通过。
- 回环夹具另将实际 WPF 窗口最小化，再提交新配置。Viewer 收到确认和新代次关键帧后，窗口隐藏期间保持等待。本次从恢复窗口到 GPU 呈现确认并重新启用视口输入为 21.1 ms，包含夹具轮询。
- H.264 编解码的 BGRA/NV12 转换着色器也在构建时生成。原生画质探针与实际编解码路径共享该字节码。本机 `--text-quality-suite` 的 CPU/GPU 转换对照、Intel Quick Sync 硬件编解码和 39 项 GPU 视口检查通过。
- HDR 桌面转换也改为构建时编译，原生 DLL 移除对运行时 D3DCompiler 的链接。本机 55 项采集和颜色契约以及九组色调映射样本通过。实际 2560×1440 HDR 捕获由 Windows Graphics Capture 提供 FP16 源并执行 scRGB 到 SDR 转换，系统 SDR 白点为 240 nit。
- 媒体版本拒绝：`dotnet run --project src/RelaxDesk.Smoke -c Release -- <Host.dll> --reject-video-version` 通过固定证书的 TLS 回环向合成 Host 发出上一版请求，要求返回无附加载荷的升级提示，并在审批前关闭。核心套件另验证 Viewer 收到上一版审批后按升级原因终止，文件、剪贴板和音频附件均未建立。
- 编码器 A/B：`RelaxDesk.Viewer --office-text-quality software|hardware`、`--text-quality-suite <dir>`。
- 性能：`scripts/benchmark-video.ps1`、`scripts/measure-resources.ps1`、`scripts/measure-adaptive-control.ps1`。
- 双机：按 [WEAK-NETWORK-TESTING.md](WEAK-NETWORK-TESTING.md) 的矩阵记录；不要把编码目标当成链路实测。
- 本地构建的自包含 Windows x64 角色 ZIP 版本为 `0.4.2-roles.20261206-200316.g10c522c`，位于 `build/mstsc-current-roles`。解包后 4:4:4 回环显示 60 帧，导出 ZIP 中的解码 P50/P95 为 3.51/4.12 ms。GPU 分辨率切换与最小化恢复通过。修正限速夹具以实际经过时间累计字节额度后，共享 512 KiB/s 下的 Auto 下载与 SHA-256 验证通过，视频在下载期间从 TCP 切至 UDP。相同角色包的 83 项解包验收通过，报告在 `build/mstsc-current-role-verification-v3/result.json`。系统服务预览与物理双机未执行。
- 在具备 H.264 硬件解码和交互桌面的 Windows 机器上，给 `scripts/verify-role-packages.ps1` 加上 `-VerifyMstscVideo`，即可用解包后的 Host、Viewer 和内置 FFmpeg 执行 4:4:4 呈现、诊断 ZIP、GPU 分辨率切换及最小化恢复检查。该选项也检查静止桌面夹具的同尺寸 GPU 码率切换计时，以及包内软件 MFT 的码率属性读回与实际输出采样。
- 使用该选项复测同一套角色包，87 项断言通过。4:4:4 诊断 ZIP 含 63 个解码样本，P50/P95 为 3.76/5.95 ms。GPU 窗口恢复到呈现确认为 22.6 ms。报告在 `build/mstsc-current-role-verification-media/result.json`。
- 含软件编码压力自动降档的 Windows x64 自包含角色包版本为 `0.4.2-roles.20261206-203847.g26e1c65`，位于 `build/mstsc-cpu-roles`。启用 `-VerifyMstscVideo` 的解包验收通过 88 项，解包的 Viewer 在 13.85 秒内从 1080p 降到实际呈现的 720p。报告在 `build/mstsc-cpu-role-verification/result.json`。物理双机和系统服务预览仍未执行。
- 含媒体配置协议 v3 的自包含角色包版本为 `0.4.2-roles.20261206-205700.gbd2cb3f`，位于 `build/mstsc-fallback-roles`。启用 `-VerifyMstscVideo` 的本机解包验收通过 89 项，报告位于 `build/mstsc-fallback-role-verification/result.json`。Viewer 在 1640×640 合成回环中呈现 60 帧 4:4:4，呈现速率为 21.61 FPS，解码 P50/P95 为 3.54/4.47 ms。注入编码故障后，Viewer 呈现第 2 代 4:2:0。独立的解包测试也确认 Host 在征求批准和建立媒体通道前拒绝上一版媒体配置。物理双机和系统服务预览未执行。
- 媒体配置协议 v4 的自包含角色包 `0.4.2-roles.20261206-214806.g4bf116e` 位于 `build/mstsc-video-v4-roles`，解包验收通过 95 项。新增用例覆盖首帧设置与 Host 夹取、旧版拒绝、Viewer FFmpeg 重启、4:4:4 发送限速及 GPU 降级提示。完整验收中 1640×640 解码 P95 为 31.90 ms。同一包独立复跑两次，各呈现 60 帧，解码 P50/P95 分别为 3.96/4.66 ms 和 4.04/5.23 ms。报告与复跑日志位于 `build/mstsc-video-v4-verification`。物理双机和机器级服务预览未执行。
- 媒体配置协议 v5 的自包含角色包 `0.4.2-roles.20261206-222917.gc584650` 位于 `build/mstsc-video-v5-roles`，解包验收通过 99 项，报告位于 `build/mstsc-video-v5-verification-final/result.json`。新增检查覆盖码率限帧提示、主动 CBR 回退和 1440p RGB 从 UDP 切换到 TCP。1640×640 的 4:4:4 位图回环呈现 60 帧，解码 P50/P95 为 3.57/4.22 ms，诊断 ZIP 含三段解码计时。若用源码构建的 Smoke DLL 执行验收，须把同次构建的 `RelaxDesk.Native.dll` 放在 Smoke DLL 旁，以运行首帧解码用例。物理双机和机器级服务预览未执行。
- 使用相同 v5 解包程序另跑 4 个双 4K 合成用例，覆盖位图、GPU 零整帧读回、单屏故障隔离和 6 Mbit/s Host 预算的三路分配。四个用例均验证配置代次变化后两路流在原窗口重新绑定，断开后原生资源归零。日志位于 `build/mstsc-video-v5-verification-final/dual-4k-*-contracts.txt`，后续 `-VerifyMstscVideo` 会自动执行。物理混合 DPI 双屏仍待验证。

- 自包含 Windows x64 角色包 `0.4.2-roles.20261206-230829.g4fc90d5` 的本机解包验收通过 102 项。两条独立流在 30 FPS 至 15 FPS 的重绑定后均回读 2 Mbit/s 峰值受限 VBR。同次构建、同一原生 DLL 的 Smoke 通过 100 kbit/s CQ 回退及四项本机真屏采集检查。解包 Viewer 呈现 60 帧 4:4:4，诊断 ZIP 解码 P50/P95 为 3.51/4.26 ms。产物及报告位于验证工作树的 `build/mstsc-current-role-zip` 和 `build/mstsc-current-role-verification/result.json`。物理双机和机器级服务预览未执行。
- 自包含 Windows x64 角色包 `0.4.2-roles.20261206-232854.gf26f58d` 的本机解包验收通过 113 项。新增覆盖逐屏断流与首帧超时、同尺寸解码器和 GPU 交换链复用、体验档位、Host 编码策略、VBR/GOP 及连接文件导入。解包 Viewer 在五个同尺寸代次中只创建一个 GPU 交换链，接收到首帧提交的 P50 为 0.77 ms。4:4:4 诊断 ZIP 的 64 个解码样本 P50/P95 为 3.56/4.06 ms。产物位于验证工作树 `build/mstsc-roles-f26f58d2`，报告位于主工作树 `build/mstsc-package-verify-f26f58d2/result.json`。只读服务预检在当前普通账户返回 `UnauthorizedAccessException`，最终套件显式跳过该项。物理双机未执行。
- 自包含 Windows x64 角色包 `0.4.2-roles.20261207-004602.g4c6a411` 的本机解包验收通过 118 项。静止合成 TLS 回环确认第 2 代保持 1640×640，码率从 8 降到 4 Mbit/s，GPU 无整帧读回，单次请求到提交为 247.57 ms。包内软件 MFT 探针的三段各输出 90 帧。完整套件的 4:4:4 诊断 ZIP 有 142 个解码样本，P50/P95 为 3.45/4.11 ms。ZIP 位于 `build/mstsc-delivery-roles-4c6a4117`，报告位于 `build/mstsc-delivery-verify-4c6a4117/result.json`。机器级服务预检、原生 ICE 自适应矩阵及物理双机未执行。
- 在同一桌面按旧、新、新、旧顺序隔离执行 4:4:4 合成回环，各呈现 60 帧。`gf26f58d` 角色包为 9.69–9.71 FPS，`g4c6a411` 为 9.70–9.71 FPS，本轮未复现两版间的呈现速率差异。新包另用内置 FFmpeg 在本机 2560×1440 HDR 采集上提交 30 帧位图，解码 P50/P95 为 19.28/22.56 ms，位图提交为 17.84/19.57 ms。该探针在同一进程内执行采集、编解码和提交。复测日志与解包报告放在同一目录。
- Viewer 主窗口的位图路径在写锁繁忙时复用一张备用位图。本机三对 2560×1440 HDR 实屏对照中，位图提交 P50 从 18.45–19.12 ms 降到 0.54–0.57 ms，P95 从 20.40–21.41 ms 降到 0.81–1.05 ms。计时止于 WPF 提交，屏幕显示和物理双机链路仍待验收。[4:4:4 提交对照](../guides/RGB-LOSSLESS-SETTINGS.md)
- 相同 `g4c6a411` 角色包使用 `-VerifyAdaptiveIce -VerifyDirectQuicReconnect` 完成 98 项解包断言，另存于 `build/mstsc-delivery-network-4c6a4117/result.json`。测试客户端用 `-p:RelaxDeskIceTests=true` 构建，原生 DLL 与包内逐字节匹配。直连 TCP 的用例覆盖升级、回落后重新升级、取消和附加失败。原生 ICE 网络变化夹具在重试冷却期间继续接收 324 张 TCP 帧，首帧至升级关键帧为 15.54 秒，切断已选 UDP 路径到恢复 Relay 视频为 1.18 秒。后台升级期间控制、文件、音频和剪贴板连接保持原绑定。关闭后台升级和注入 QUIC 附加失败的用例也通过。源码另外通过 252 项设置与自动画质、28 项逐屏区域与输入、18 项独立媒体流契约。
- 同一角色包的原生 ICE 补测在上下行各加 180 ms 时，于无丢包观察中收到 61 帧，切断 UDP 后 797 ms 收到 Relay 帧。每 50 个下行 UDP 数据报丢弃一个时，五轮均恢复到同一会话的非空 Relay 关键帧，两轮自动回退用时 4.38–4.46 秒，三轮由夹具断路后用时 723–1225 ms，代理队列无溢出。丢包轮次的 UDP 帧数单独记录，无丢包轮次仍要求至少十帧。三轮断路前仅收到 6–8 帧，修正夹具后均完成了恢复检查。原始记录见同一网络验收目录的 `packaged-ice-delay*-fixed-*.txt`，物理双机 A/B/C 待测。
- `-VerifyMstscVideo` 增加双 4K 位图的持续软件解码、硬件解码和单屏硬解故障回退。Windows x64 自包含角色包 `0.4.2-roles.20261207-013019.gf4c2e01` 通过 122 项解包断言。三个新用例均通过，每路提交 12 帧并核对末帧变色。在这次解包回环中，双路软件解码 P50 为 164.20–164.34 ms，双路硬件解码含读回为 11.85–17.53 ms。同次解包的 4:4:4 回环呈现 60 帧，解码 P50/P95 为 3.44/4.16 ms。ZIP 位于 `build/mstsc-decode-roles-f4c2e01f`，报告为 `build/mstsc-decode-verify-f4c2e01f/result.json`。本轮跳过机器级服务预览。本机交互桌面只报告一台 2560×1440 屏幕，物理混合 DPI 双屏仍待测。
- Windows x64 自包含角色包 `0.4.2-roles.20261207-020207.gff0ed35` 的解包 1640×640 合成回环中，Viewer 提交 60 帧 4:4:4 位图，提交速率为 29.20 FPS，解码完成至提交 P95 为 0.72 ms。Host 发送为 28.01 FPS，发送帧间隔 P95 为 36.67 ms。两端采用各自的采样窗口。解包 Viewer 也通过最小化恢复、FFmpeg 重启和运行期回退。静止画面同尺寸切换码率后首次 GPU 提交耗时 187.58 ms，未发生整帧读回。角色 ZIP 位于 `build/mstsc-current-media-roles-ff0ed351`。
- 上述包同时启用 `-VerifyMstscVideo -VerifyAdaptiveIce -VerifyDirectQuicReconnect`，通过 137 项解包断言。纯 GPU 逐屏窗口的解码和呈现整帧读回均为 0，软硬解位图与单屏回退也通过。后台 ICE 在网络变化后重新提名并升级，切断 UDP 后在原会话内恢复 Relay 视频。报告为 `build/mstsc-current-media-verify-ff0ed351/result.json`。另用解包 Viewer 和包内 FFmpeg 运行 `--physical-444-bitmap-tls`，验证 2560×1440 HDR 保留桌面的 30 帧，采集调用至 WPF 提交 P95 为 65.06 ms，TLS 传输 P95 为 1.07 ms。实屏日志为同目录的 `packaged-physical-444-bitmap-tls.stdout.txt`。本轮跳过机器级服务预览，物理双机和混合 DPI 双屏仍待测。
- Viewer 主窗口的位图路径统一使用按需提交。解码线程最多排队一个通知，UI 取最新帧，同时保留 WPF 合成回调。最小化时保留最新待提交帧，窗口恢复时可提交它。在相同 Host 的 1640×640、4:2:0 TCP/TLS 合成回环中，按新、旧、新、旧、新顺序各测 60 帧。位图提交速率从 9.76 升至 27.74–27.76 FPS，接收完整媒体帧至提交的 P95 从 35.79–36.43 ms 降至 2.93–3.01 ms。只保留解码通知的试验版位图提交 P95 为 63.75–66.72 ms，最终版本为 0.49–0.51 ms。原始日志分别位于 `build/mstsc-bitmap-dispatch` 和 `build/mstsc-bitmap-dispatch-hybrid`。物理屏幕帧率和双机延迟仍待测。
- Windows x64 自包含角色包 `0.4.2-roles.20261207-045910.g86c65fd` 含 4:4:4 帧内码流和像素管道优化，ZIP 及 SHA-256 校验文件位于 `build/mstsc-latest-roles-86c65fd0`。`-VerifyPhysicalMotion` 使用解包后的 Host、Viewer 和内置 FFmpeg，在同一台 2560×1440 HDR Windows 机器上验证 4:2:0 和 4:4:4 的生产 TCP/TLS 路径。两组均提交 60 个不同实屏标记，分别为 18.71 和 18.99 FPS。Viewer 解码 P95 分别为 6.29 和 19.28 ms，绘制请求至 WPF 位图提交 P95 分别为 124.87 和 146.06 ms。另在 1640×640 的解包合成回环中提交 60 帧 4:4:4，诊断 ZIP 含 68 个解码样本，P50/P95 为 2.83/3.76 ms。物理双机、混合 DPI 双屏和屏幕发光时刻仍待验收。[实屏运行入口](BENCHMARK-COLLECTION.md#production-host-motion-on-one-windows-machine)
- 同次验收启用 `-VerifyMstscVideo -VerifyPhysicalMotion -VerifyAdaptiveIce -VerifyDirectQuicReconnect`，共通过 140 项断言。包括媒体版本拒绝、FFmpeg 重启与 4:2:0 回退、独立双 4K 窗口、文件续传、QUIC 回退与原生 ICE 恢复。机器级服务预检本轮跳过。报告位于 `build/mstsc-latest-verify-86c65fd0/result.json`。
- 待双机复测的 Windows x64 自包含角色包为 `0.4.2-roles.20261207-055158.g9ed052a`。两份 ZIP 及 SHA-256 文件位于 `build/mstsc-session-roles-9ed052a`。同机解包回环使用 2560×1440 物理桌面，4:2:0 与 4:4:4 各提交 60 帧，分别为 17.98 和 18.72 FPS。Viewer 解码 P95 分别为 6.07 和 19.21 ms，绘制请求到 WPF 位图提交 P95 分别为 123.76 和 143.75 ms。解包 Host 的输入空闲和会话时长上限分别在批准后 60.02 和 60.01 秒结束，均释放全部原生资源。解包 Viewer 分别用合成事件验证到期提示和停止重连。实际双机、混合 DPI 双屏和屏幕发光时刻仍待现场验收。[角色包复测](../acceptance/PHYSICAL-ACCEPTANCE.md#mstsc-对齐双机复测)
- 新版角色包同时启用 `-VerifySessionLimits -VerifyMstscVideo -VerifyPhysicalMotion -VerifyAdaptiveIce -VerifyDirectQuicReconnect`，通过 144 项断言，覆盖逐屏解码、文件续传、持续丢包后的 QUIC 回退和原生 ICE 恢复。验收跳过机器级服务预检。报告位于 `build/mstsc-session-role-verify-9ed052a-final/result.json`。
- 含 Host RGB 压缩更新的 Windows x64 自包含角色包 `0.4.2-roles.20261207-071239.gc263a14` 位于 `build/mstsc-rgb-bounded-roles`。`-VerifyMstscVideo -VerifyPhysicalMotion` 通过 128 项解包断言，报告位于 `build/mstsc-rgb-bounded-package-verification/result.json`。同机 2560×1440 HDR 固定证书回环中，4:2:0、4:4:4 和 RGB 各测量 60 个实屏标记，提交速率为 18.71、18.26 和 18.33 FPS。RGB 用例跳过序号 11，从一次刷新后的独立帧 13 继续呈现。本轮跳过机器级服务预检，物理双机仍待验证。[双机复测](../acceptance/PHYSICAL-ACCEPTANCE.md#mstsc-对齐双机复测)
- 含 Host 软件 H.264 优化的 Windows x64 自包含角色包 `0.4.2-roles.20261207-081609.g1819c77` 位于 `build/mstsc-encoder-path-roles`。两份 ZIP 的 SHA-256、解包清单中 1,499 个文件和两端原生 DLL 一致性均通过校验。`-VerifyMstscVideo -VerifyPhysicalMotion -VerifyPhysicalEncoderPaths -VerifyAdaptiveIce -VerifyDirectQuicReconnect` 共通过 153 项断言，报告位于 `build/mstsc-encoder-path-package-verification-final/result.json`。软编、硬编各通过 60 帧实屏采样，4:4:4 实屏解码 P95 为 15.48 ms，RGB 跳过序号 11 后通过一次刷新恢复。机器级服务预检已跳过，物理双机仍待现场验收。[包内软硬编与 GPU 采样](../../benchmarks/2026-12-07-software-h264-encode.md#解包产物复测)
- 含 4:4:4 六线程协商的 Windows x64 自包含角色包 `0.4.2-roles.20261207-100445.g3e5535c` 位于 `build/mstsc-444-six-thread-roles`。`-VerifyMstscVideo -SkipMachineServicePreview` 共通过 128 项断言，校验了两份 ZIP 的 SHA-256、解包清单的 1,499 个文件及原生库一致性。16 和 8 个逻辑处理器预算下均呈现了 60 帧合成 1440p 4:4:4，进程检查分别确认了 Host 与 Viewer 的 FFmpeg 编解码启动参数为 6/6 和 4/4。结果位于 `build/mstsc-444-six-thread-role-verification/result.json` 与 `worker-thread-arguments.json`。本轮主屏处于关闭状态，物理采集、双机与机器级服务预检未执行。[六线程对照](../guides/RGB-LOSSLESS-SETTINGS.md#444-六线程协商)
- `scripts/benchmark-office-motion.ps1` 串行采集双机办公滚动的五种位图模式，交替轮次顺序，核对请求帧率、位图尺寸、标记数和实际编码路径。带编号标记的合成 Host 与解包后的 Viewer 在 1440p、30 FPS 下通过 4:4:4 → RGB → RGB → 4:4:4 四轮固定证书 TLS 回环，每轮单独审批并提交 893 个测量帧。缺少已保存登录时，两轮失败日志与 `INCOMPLETE` 摘要均保留。结果位于 `build/mstsc-office-matrix/{synthetic-proof,negative-proof}/summary.json`。该回环验证采集流程，真实双机和输入到发光仍待现场采样。[双机采集命令](BENCHMARK-COLLECTION.md#repeatable-office-motion-across-two-windows-pcs)
- 稳态采样记录 UTC 时间窗口，使用 `-MeasureViewerResources` 可关联 Viewer 的 CPU 区间和 GPU 引擎观察。用合成 Host 和 Release Viewer 在本机验证 1440p、30 FPS 的五个模式，各通过一次 TLS 会话审批。每轮提交 892–893 帧，窗口为 30.012–30.027 秒，均找到窗口内的 20 个 Viewer CPU 区间与 21 次 GPU 引擎观察。另启的 Host 采样在硬编轮开始后加入，匹配 8 个 CPU 区间，后四轮各匹配 20 个。`test-benchmark-tools.ps1` 通过 24 项检查。汇总和 Host 记录位于 `build/mstsc-office-resource-matching` 下的 `full-matrix-retry/summary.json` 与 `synthetic-host-resources.json`。双机资源占用与 MSTSC 响应仍待现场验收。[资源采样方法](BENCHMARK-COLLECTION.md#repeatable-office-motion-across-two-windows-pcs)
- 上一轮验证的角色包是 Windows x64 自包含版 `0.4.2-roles.20261207-105730.g0d8e121`。`build/mstsc-current-role-0d8e121c/roles` 中的两份 ZIP 通过 SHA-256 校验。解包后验证了 1,499 项清单文件，Host 和 Viewer 的原生 DLL 与本次构建一致。启用 `-VerifyMstscVideo -VerifyAdaptiveIce -VerifyDirectQuicReconnect -VerifyFirstFrameDiagnostics -SkipMachineServicePreview` 共通过 144 项断言，另通过 308 项核心画质协议与自适应检查。解包 Viewer 的 4:4:4 诊断 ZIP 含 69 个解码样本，P50/P95 为 2.77/3.41 ms，并记录实际位图路径。关闭垂直同步的 GPU 回环使用 `0x208` 提交标志，独立双 4K GPU 窗口、位图回退、96 项 WPF 输入检查和 QUIC／ICE 恢复也通过。报告为同目录的 `verification/result.json`。本机显示器处于关闭状态，本机实屏、双机和机器级服务预检未执行。[双机采样步骤](../acceptance/PHYSICAL-ACCEPTANCE.md#mstsc-对齐双机复测)
- 上一轮 Windows x64 自包含包为 `0.4.2-roles.20261207-113127.g6a64c5a`。两份 ZIP 和 SHA-256 文件位于 `build/mstsc-current-role-6a64c5a9/roles`。两端的原生库与上次构建一致。解包校验 1,499 项清单文件，并以相同的自动化选项通过 144 项断言。Viewer 在 Host 固定帧率、码率和分辨率的回环中跳过无效的自动调档，手动请求仍能看到限制原因。4:4:4 诊断 ZIP 的 69 个解码样本 P50/P95 为 2.91/3.59 ms。核心完整套件通过 22,530 项检查。报告位于同目录的 `verification/result.json`。本轮只执行本机自动化回环，物理双机、MSTSC 输入到发光和机器级服务预检仍待验收。[双机采样步骤](../acceptance/PHYSICAL-ACCEPTANCE.md#mstsc-对齐双机复测)
- 补齐上述 PR1 检查后，使用同一对角色 ZIP 和相同选项重新解包，完整验收通过 148 项断言。报告位于 `build/mstsc-pr1-delivery/verification/result.json`。本机显示器处于关闭状态，未复跑实屏用例。
- 当前双机待测角色包是 Windows x64 自包含版 `0.4.2-roles.20261207-120045.g594345d`。两份 ZIP 和 SHA-256 文件位于 `build/mstsc-current-role-594345d6/roles`。解包校验 1,499 项清单文件。启用 `-VerifyMstscVideo -VerifyAdaptiveIce -VerifyDirectQuicReconnect -VerifyFirstFrameDiagnostics -SkipMachineServicePreview` 通过 150 项断言，新增窗口跟随跳过 Host 上限内的无效请求及文件限速跟踪协商值的检查。解包的 4:4:4 诊断 ZIP 有 69 个解码样本，P50/P95 为 2.83/3.84 ms。报告位于同目录的 `verification/result.json`。本轮为本机合成回环，物理双机和 MSTSC 输入到发光仍待验收。[双机采样步骤](../acceptance/PHYSICAL-ACCEPTANCE.md#mstsc-对齐双机复测)
- Windows Server 2022 Host 和 Windows 11 Home Viewer 已通过 SSH 转发完成四轮 1440p 短测及两轮 30 秒稳态采样。4:2:0 软编硬解稳态提交 886 帧，4:4:4 提交 436 帧。[双机采样记录](../acceptance/PHYSICAL-ACCEPTANCE.md#双机-ssh-转发媒体采样)
- 同一对机器在局域网直接运行四轮 30 秒、1440p 稳态采样，每种编码各两轮。4:2:0 提交 29.49–29.50 FPS，4:4:4 提交 14.01–14.06 FPS。4:4:4 应用层视频为 91.09–91.28 Mbit/s，Viewer 网卡协商为 100 Mbit/s。混合 DPI 双屏及 MSTSC 输入到发光仍待验收。[直连采样和套接字证据](../acceptance/PHYSICAL-ACCEPTANCE.md#双机局域网直连媒体采样)

## 10. 不建议做

- **不要照搬 `.rdp` 的全部键**：色深、位图缓存、桌面合成这些是 RDP 虚拟会话的概念，和像素共享模型不对应。
- **不要用配置项掩盖默认值**：默认必须"自动且最优"，高级项只服务于排障和特殊硬件。
- **不要暴露无法验证的厂商私有开关**：MF 属性设置失败必须能探测并回退。
- **不要引入按功能授权或能力裁剪**：一次会话审批后提供全部能力（剪贴板/文件/音频/麦克风）是明确的产品决定，不要把它做成逐项开关或逐次提示。
- **不要为了对齐 MSTSC 而做独立会话/RemoteFX 模拟**：与项目定位冲突。
- **不要做隐蔽控制**：任何隐私/黑屏/无人值守能力都必须显式同意并可撤销。

## 11. 待实测的问题

1. 已记录 Intel Core Ultra 7 265K 的 1080p30 / 1080p60 软件与硬件编码 CPU 和帧时间。低端 Intel/AMD 覆盖待补。[定时编码结果](../../benchmarks/2026-12-06-h264-paced-office.md)
2. 已在同机测量滚动文字和暗部梯度的亮度及边缘误差。更多驱动和实际桌面负载待测。[画质对照](../../benchmarks/2026-12-06-h264-paced-office.md)
3. 4:4:4 Host 和 Viewer 都按画面尺寸复用 FFmpeg 进程。[本机编解码对照](../guides/RGB-LOSSLESS-SETTINGS.md#h264-444-安装及回退)已记录合成帧耗时。[百兆短 GOP 对照](../acceptance/PHYSICAL-ACCEPTANCE.md#444-短-gop-与关键帧限峰)记录了双机稳态帧率、IDR 出画间隔和丢参考帧后的恢复耗时。[IDR 与恢复复测](../acceptance/PHYSICAL-ACCEPTANCE.md#短-gop-的-idr-与恢复复测)记录了缩小 VBV 缓冲并复用已初始化编解码进程后的结果。
   - Host 将输入管道改为 BGR24，实屏 1440p 缓存帧两轮回环的编码 P50 从 12.57 ms 降为 11.40–11.79 ms。合成交替对照的呈现 FPS 接近，测试结果见同一编解码记录。
   - Viewer 在可见窗口收到新解码的 4:4:4 帧后提交最新位图。本机 1640×640 TLS 回环从解码完成到提交的 P95 由 43.32–44.71 ms 降至 0.68–0.90 ms。[交替对照记录](../guides/RGB-LOSSLESS-SETTINGS.md)
   - Host 主采集线程使用可取消的高精度帧间等待。同一合成回环请求 30 FPS 时，Host 实际发送从 21.51–21.59 提升到 27.80–27.93 FPS，发送帧间隔 P95 降至 36.55–36.66 ms。[定时器对照记录](../guides/RGB-LOSSLESS-SETTINGS.md)
   - 本机 `--physical-444-bitmap-tls` 将 2560×1440 HDR 实屏的保留帧经固定证书的 TCP/TLS 送至 WPF，三轮各提交 30 帧。采集调用开始至 WPF 提交 P95 为 63.69–65.82 ms。另有 `--physical-bitmap-motion-tls` 使用滚动文字窗口逐帧验证实屏采集、解码及 WPF 位图提交，覆盖 4:2:0 和 4:4:4。物理双机链路仍待验收。[实屏回环记录](../guides/RGB-LOSSLESS-SETTINGS.md#动态实屏-420-与-444-对照)
   - `--remote-bitmap-probe` 复用正常密码登录、指纹验证和审批，可在相同链路分别采样 4:2:0 和 4:4:4。隔离 Host 的 1640×640 合成回环中，两种模式均完成 60 帧测量。Host 禁用 4:4:4 时，探针明确报告收到 4:2:0 并以失败退出。原始记录位于 `build/mstsc-remote-bitmap-probe`，远程实机采样待执行。[运行方法](BENCHMARK-COLLECTION.md#remote-bitmap-collection)
   - `--physical-host-bitmap-motion-tls <Host.exe> <h264|h264-444>` 使用生产 Host 和 Viewer 在本机通过密码、设备证明与本地审批建立固定证书的 TLS 会话。2560×1440 HDR 实屏合成滚动文字的六轮测量均提交 60 个不同标记，4:2:0 与 4:4:4 的绘制请求至位图提交 P95 分别为 120.96–130.29 和 146.42–159.29 ms。物理双机与 MSTSC 对照仍待执行。[生产 Host 动态实屏记录](../guides/RGB-LOSSLESS-SETTINGS.md#生产-host-动态桌面)
   - 4:4:4 Host 改用 `superfast`、CAVLC 和 CRF 11 后，每帧仍可独立解码。2560×1440 HDR 的三对生产回环中，每轮 60 帧的应用层视频数据平均减少 25.0%，Host 编码 P95 从 16.90–17.31 ms 升到 21.03–21.12 ms。90 帧离线办公文字的 RGB PSNR 从 42.92 dB 升到 43.61 dB。实际 LAN 的延迟净收益待测。[4:4:4 帧内码流对照](../guides/RGB-LOSSLESS-SETTINGS.md#444-帧内码流对照)
   - 同一实屏探针可用 `--downstream-mbps` 只限制加密 TCP 视频下行。在 100 Mbit/s 的三对 1440p HDR 回环中，当前配置的 WPF 提交速率从 11.36–11.44 升至 15.16–15.18 FPS，绘制至提交 P95 从 449.80–454.67 降至 359.07–361.94 ms。80 Mbit/s 也测到改善。不限速对照的提交速率相近，当前配置的 P95 较高。[4:4:4 限速回环](../guides/RGB-LOSSLESS-SETTINGS.md#444-视频限速时的实屏回环)
   - 同样使用 CRF 11 时，HDR 采集从 WGC 池优先取最新帧。在 100 和 80 Mbit/s 的 1440p HDR 回环中，三轮 P95 的中间值分别从 365.02 降到 292.47 ms、从 428.53 降到 336.14 ms。两档提交速率仍分别约为 15 和 12 FPS。计时从绘制请求到 WPF 提交。[HDR 采集对照](../guides/RGB-LOSSLESS-SETTINGS.md#hdr-采集优先取最新帧)
   - 在独立的三对同机实屏对照中，把 4:4:4 的采集和编码安排在当前 TCP 写入的末段后，100 和 80 Mbit/s 的 Host 排队 P50 约为 8 ms。绘制至 WPF 提交 P95 的三轮中间值分别从 297.90 降到 270.27 ms、从 341.47 降到 284.86 ms，提交速率相近。不限速时队列等待接近零。[4:4:4 TCP 采集节奏](../guides/RGB-LOSSLESS-SETTINGS.md#444-tcp-采集节奏)
   - Viewer 为常驻 FFmpeg 使用 256 KiB 像素输出管道。4K 合成码流的解码 P95 从 42.86–53.21 ms 降到 18.76–21.69 ms，BGRA 像素摘要一致。固定 Host 的 1440p HDR 实屏回环中，Viewer 解码 P95 从 24.94–25.49 ms 降到 19.29–19.53 ms，WPF 提交速率仍在约 19 FPS。[像素管道对照](../guides/RGB-LOSSLESS-SETTINGS.md#444-本机像素管道缓冲)
   - 高分辨率 4:4:4 在至少 8 个可用逻辑处理器时使用 4 个编解码线程。不限速的同机 1440p 实屏回环中，编码 P95 从 21.21–21.76 降到 15.45–15.78 ms，解码 P95 从 19.49–20.71 降到 14.28–15.25 ms。100 Mbit/s 下两段编解码也缩短，绘制至 WPF 提交的 P95 范围重叠。[高分辨率线程对照](../guides/RGB-LOSSLESS-SETTINGS.md#444-高分辨率编解码线程)
   - 双方可用逻辑处理器均达到 16 时，可为高分辨率 4:4:4 共同启用 6 线程。固定办公滚动帧的本机 TLS 回环中，两端同时从 4 升到 6 线程后，解码 P95 从 14.44–15.29 降到 13.29–13.62 ms。单端提升 Host 线程的接收吞吐下降，实屏与双机仍待复测。[六线程对照](../guides/RGB-LOSSLESS-SETTINGS.md#444-六线程协商)
   - `--video-settings-contracts <Host.dll> h264-444-backpressure` 在 1640×640 合成回环中给发送端每帧增加 100 ms 延时。呈现 30 帧时，Host 编码次数由 72 降至 31–32，发送端报告的丢弃由 39 帧降至 0 帧，发送速率约 9 FPS。4:4:4 在采集和编码前只允许一帧排队。
   - 同机各四轮读取 FFmpeg 编码子进程的累计 CPU 时间。对照构建仅关闭 4:4:4 队列检查，中位数为 359.37 ms，范围 171.88–812.50 ms。优化构建的中位数为 70.32 ms，范围 31.25–187.50 ms。CPU 时间波动较大，真实双机链路仍待测量。
4. `--display-contracts` 已在合成布局中验证 `all` 并集的输入映射。Host 布局含负原点的 144 DPI 竖屏及 96 DPI 横屏，Viewer 按 100%、125%、150% 和 200% 缩放模拟坐标转换，覆盖适应窗口、降分辨率及 1:1 平移。物理混合 DPI 双屏的画面与指针仍待同场验证。
5. A/B/C 闭环模型已对比固定时延和丢包基线修正前后的策略：B/C 提前停止降档，恢复码率提高。双机链路验收待测。[弱网模型结果](../../benchmarks/2026-12-06-adaptive-network-model.md)
6. Host 策略界面、包内裁决及安装载荷默认值已验证。干净账户安装后的物理桌面会话待复测。[Host 策略交付验证](../../benchmarks/2026-12-06-host-video-policy-delivery.md)
7. MSTSC 和 RelaxDesk 共用的输入响应靶面可由 `--input-latency-target` 启动。本机 Release 构建通过 92 项 WPF 输入契约，覆盖靶面黑白像素、F8、鼠标左键、重复输入和 F7 重置。相机帧汇总通过 6 项生成数据测试，涵盖等量试次、响应 P50/P95 和超时计数。实机同场拍摄仍待执行。[输入到发光采样](../acceptance/PHYSICAL-ACCEPTANCE.md#mstsc-输入到发光采样)
8. Windows RGB 原画路径支持 TCP 差分分块。两轮同机 1440p HDR 整像素滚动对照在 60 Mbit/s 下把绘制至 WPF 提交 P95 从 376.58–376.65 ms 降到 158.84–159.39 ms。不限速时差分增加了编解码时间和提交延迟。[RGB 差分实屏回环](../guides/RGB-LOSSLESS-SETTINGS.md#windows-rgb-差分实屏回环)
   - 独立 RGB 帧按块读取 Deflate。1440p 合成分块帧的解码 P95 从 13.35–15.03 ms 降到 9.21–10.94 ms，逐字节验证像素一致。首帧及刷新在双机会话中的收益仍待测。[独立分块解码对照](../guides/RGB-LOSSLESS-SETTINGS.md#独立-rgb-分块解码)
   - 将压缩选择移到发送线程后，不限速的 Host 编码 P50 从 14.64–15.00 ms 降到 10.47–10.77 ms，绘制至提交 P95 未改善。60 Mbit/s 下的提交 P95 两轮分别缩短 6.30 和 7.34 ms，差分帧数保持 58/60。[Host 压缩对照](../guides/RGB-LOSSLESS-SETTINGS.md#host-延后选择压缩)
   - 远程位图探针增加 `rgb-full` 和 `rgb`，采集同一链路上的 Host 采集与编码耗时、Viewer 解码与提交耗时及 RGB 帧类型。生产与试验采集节奏的同机对照保留在原画记录中。[远程位图采样](BENCHMARK-COLLECTION.md#remote-bitmap-collection) · [采集节奏试验](../guides/RGB-LOSSLESS-SETTINGS.md#rgb-tcp-采集节奏试验)
   - 独立的 `--office-motion-target` 按物理像素滚动同一办公文字场景。远程探针使用 `--office-motion` 时只统计不同的画面标记。2560×1440 HDR 同机 TCP/TLS 回环中，4:2:0、4:4:4、整帧 RGB 和差分 RGB 均通过 5 个预热标记及 60 个测量标记，差分 RGB 检出并排除了一次重复提交。标记回绕、重复和缺失计数以及倒序、遮挡、位图不一致的拒绝也通过验证。日志位于 `build/mstsc-remote-office-motion`。[双机滚动步骤](BENCHMARK-COLLECTION.md#repeatable-office-motion-across-two-windows-pcs)
   - 同版本 Host 和 Viewer 自包含角色包 `0.4.2-roles.20261207-073622.g15d4747` 位于 `build/mstsc-office-motion-roles`。本轮校验两份 ZIP 的 SHA-256 和解包清单的 1,495 个文件。从解包目录运行独立靶面、Host 和远程探针，四种模式各通过 60 个测量标记。4:2:0、4:4:4、整帧 RGB 和差分 RGB 的提交速率分别为 21.17、20.57、21.37 和 21.14 FPS。日志位于 `build/mstsc-office-motion-role-verification`。本次是同机实屏回环，物理双机仍待测。
