# RelaxDesk 架构

RelaxDesk 共享 Windows 当前物理桌面。Windows 连接端使用 WPF，Android 连接端使用原生 Activity、MediaCodec 和 Surface。Host 核心不依赖 UI 或 RelaxKonOS，不创建独立 RDP 会话，不修改 Windows RDP 组件。

## 画面与操作如何传递

```mermaid
flowchart LR
    D["Host 当前物理桌面"] -->|"桌面像素"| C["Host 采集与编码"]
    C -->|"加密视频通道"| V["Viewer 解码与显示"]
    U["Viewer 键盘与鼠标"] -->|"已认证控制通道"| I["Host 校验与输入注入"]
    I -->|"应用到交互桌面"| D
```

## 组件边界

| 组件 | 职责 |
| --- | --- |
| Core | 协议解析、认证与会话状态、授权、质量控制及诊断模型 |
| Rendezvous | HTTPS 设备目录与独立的透明 Relay 通道配对。SQLite 保存设备登记和撤销，在线状态及 Relay 会话在内存中管理 |
| Host / HostShell | Host 协调网络和会话；HostShell 提供本机设置、明确批准和服务维护入口 |
| Windows 平台层与 native 模块 | 交互会话检查、采集、输入、剪贴板、音频及图形/编解码互操作 |
| Windows Viewer | 本地设备库、连接配置编辑、后台在线探测、独立会话窗口、解码与显示、本地输入及桌面资源集成 |
| Android Viewer / Android.Media | Android UI、MediaCodec 与 RGB 无损 Surface 渲染，以及可独立测试的队列、视口、生命周期逻辑 |
| Service | 小型本地会话协调 broker；不在 Session 0 采集桌面或处理媒体 |

平台无关状态与授权逻辑和 Windows 图形、UI、服务保持分离。C++20 模块用于 DXGI、D3D11 和 Media Foundation 互操作。

```mermaid
flowchart TB
    subgraph HostPC["受控端 Windows"]
        HS["HostShell (设置与审批界面)"]
        H["Host 核心 (会话/编解码/网络)"]
        SVC["Service Broker (Session 0)"]
        EI["ElevatedInput (交互会话 SYSTEM 辅助)"]
        HS <-->|"本机控制/日志"| H
        H <-->|"授权 IPC"| SVC
        SVC -->|"按需拉起"| EI
        EI <-->|"安全桌面画面与特权输入 IPC"| H
    end

    subgraph Relay["Rendezvous (可选自建中转)"]
        DIR["HTTPS 目录与管理后台 (RelayAdmin)"]
        RB["RelayBroker (WSS / 单端口 UDP 转发)"]
        DB[("SQLite (WAL 持久化登记与授权)")]
        DIR <--> DB
        RB -.->|"批量撤销校验"| DB
    end

    subgraph Clients["连接端 Viewer"]
        WV["Windows Viewer (WPF + D3D11)"]
        AV["Android Viewer (MediaCodec + HardwareCanvas)"]
    end

    H <-->|"端到端 TLS 控制 / 剪贴板 / 文件 / 音频"| WV
    H <-->|"端到端 TLS 控制 / 文件 / 音频"| AV
    H <-->|"QUIC Datagram 或 TCP/TLS 视频"| WV
    H <-->|"QUIC Datagram 或 TCP/TLS 视频"| AV
    H <-->|"租约与中继隧道"| Relay
    Relay <-->|"目录查询与中继隧道"| Clients
```

普通桌面采集每 250 毫秒复查显示拓扑，待刷新或采集初始化遇到拓扑竞争时会提前复查。普通指针移动最多复用 100 毫秒内验证过的显示几何，按键、点击、滚轮和特权输入仍在注入前校验。拓扑刷新预算用尽时，暂停画面更新和输入，等待下一次允许的刷新。

Windows Viewer 只在手动选择的显示器成功呈现后记住它。重连收到首帧后，Viewer 在 Host 本次授权范围内按物理显示器标识查找并请求恢复。显示器编号可变，实体显示器缺失时沿用 Host 的初始选择。该偏好保存在本地设备库。

Windows Viewer 的「连接信息 → 导出诊断包」把当前会话的数值统计、本机系统版本、编解码器能力和允许导出的 Viewer 事件写入本地 ZIP。事件最多从当前日志末尾读取 128 KiB，只保留当前会话的白名单事件名称和 HRESULT。端点、活动 ID、异常原文、凭据及原始日志留在本机。日志或能力探测不可用时，ZIP 中会记录对应状态并保留其他数据。

### 会话内临时修改宿主机分辨率

Host 在显示协议 v2 的 `DisplaySessionInfo.Resolution` 可选字段中发布当前屏幕可用的尺寸。共享全部屏幕时目标为主屏。旧 Host 未发布该字段时，Viewer 隐藏入口。Windows 和 Android 均要求用户确认。传输画质和本地缩放设置不触发系统模式修改。

Host 只在控制授权有效、当前显示代次已就绪且目标在授权内时处理 `host-resolution-v1`。它校验序号、代次、屏幕、已发布的尺寸和实时拓扑。切换前暂停输入、释放按键，复核控制权限和物理显示器身份，在交互式控制台上用 `ChangeDisplaySettingsExW` 先测试再临时应用宽高，不更新注册表。失败返回 `host-resolution-failed-v1`。暂停后沿用拓扑刷新、重建采集、客户端配置确认和首帧呈现确认流程。

`HostResolutionLease` 按物理显示器身份记录第一次修改前和最近一次应用的尺寸。控制会话退出时在 `finally` 中恢复并读回验证。设备编号变化时按身份重新定位，无法唯一定位、旋转或尺寸被本地另改时不强行覆盖。恢复失败写入 Host 日志并通知 HostShell。该记录只存在于进程内，进程被强制终止时无法保证恢复。

## 画面与输入

Windows 使用 Desktop Duplication / Windows Graphics Capture 与硬件 H.264；另有明确的兼容回退。视频使用有界队列，并携带帧、显示与视频设置代次。硬件支持、HDR、驱动和桌面状态影响实际可用路径。

```mermaid
flowchart LR
    subgraph Capture["Host 采集 (DXGI / WGC)"]
        CAP["桌面纹理捕获"]
        HDRSPLIT{"retain_hdr 且 FP16?"}
        LHDR["保留 linear_hdr (跳过逐帧 SDR 转换)"]
        SDRCONV["desktop_converter (4 槽位 SRV 缓存)"]
        CAP --> HDRSPLIT
        HDRSPLIT -->|"是"| LHDR
        HDRSPLIT -->|"否 / 回退时懒转换"| SDRCONV
    end

    subgraph Encode["Host 编码与发送"]
        ENC["MF 硬件 H.264/HEVC / FFmpeg 4:4:4 / RGB 无损"]
        TX["RDM2 合并写入 (QUIC rd_quic_wait 或 TCP/TLS)"]
        LHDR --> ENC
        SDRCONV --> ENC
        ENC --> TX
    end

    subgraph Render["Windows Viewer 解码与 D3D11 呈现"]
        DEC["DXVA 硬件解码 (Texture2DArray) / 软解"]
        PATH{"显示模式?"}
        ONE["单趟直采 (1:1 或最近邻 / HDR 直采)"]
        PASS1["Pass 1: ps_nv12_to_rgb (源分辨率双边重建)"]
        PASS2["Pass 2: ps_scale_rgb (Catmull-Rom / 双线性)"]
        CUR["光标合成 (BGRA Alpha 直混 / XOR 背景拷贝)"]
        SWAP["DXGI SwapChain 呈现"]
        TX --> DEC
        DEC --> PATH
        PATH -->|"1:1 / 最近邻 / HDR"| ONE
        PATH -->|"非 1:1 SDR 缩放"| PASS1 --> PASS2
        ONE --> CUR
        PASS2 --> CUR
        CUR --> SWAP
    end
```

标准 HEVC 视频可单独协商 [Main10 4:2:0 HDR](design/HEVC-MAIN10-HDR.md)。Host 从 HDR 桌面的线性 FP16 画面生成 P010 PQ，Windows 与 Android Viewer 按帧识别 HDR。任一端缺少能力时沿用 SDR，运行中拒绝 HDR 也可保留普通 HEVC。

Host 为协商到 60 FPS 及以上的 Windows Graphics Capture 会话设置最小更新间隔。支持 `MinUpdateInterval` 的系统使用原间隔与半个目标帧周期中的较短者，为显示刷新周期取整留出余量。切回较低档位时恢复该会话的原间隔。实际发送节奏仍受协商设置、编码负载和传输背压约束。采集诊断的 `wgc_min_update_interval_100ns` 记录系统回读值。[WGC 最小更新间隔](https://learn.microsoft.com/en-us/uwp/api/windows.graphics.capture.graphicscapturesession.minupdateinterval?view=winrt-26100)

媒体设置协议版本为 5。Host 和 Viewer 必须使用同一版本，版本不匹配时提示更新两端。Host 以请求序号确认设置变更，并返回实际生效值、策略标志和新代次。Windows 和 Android Viewer 校验生效值符合请求上限和对应的策略标志后才接收新代次。首帧呈现且冷却结束后可请求下一次变更。若关键帧先于控制确认到达，Viewer 在确认后请求补发。

Windows Viewer 在可用逻辑处理器达到 16 且 4:4:4 FFmpeg 探测通过时，可在密码会话申请 `h264-444-six-threads`。Host 在同一处理器门槛和 4:4:4 可用条件下批准。批准后，至少 3,686,400 像素的帧由双方各用 6 个 FFmpeg 编解码线程。其他情况沿用各自的 2 或 4 线程预算。标记随会话授权协商，媒体帧格式仍为 RDM2。

Windows Viewer 与 Android Viewer 在握手的 `VideoProfile` 中请求编码器偏好、GOP 和 `QsvIntraRefresh`。新建首选项默认请求 120 秒 GOP、优先渐进刷新。标准 4:2:0 的 H.264、HEVC、AV1 共用间隔设置，Host 按配置帧率换算帧数。保留原编解码协商顺序。MFT 拒绝自定义值时尝试既有默认值。工具栏显示 MFT 回读值，强制刷新仍可提前插入关键帧。受限 VBR 使用当前协商的码率目标作为 MFT 峰值。只有模式与峰值均可回读时才使用该路径，MFT 拒绝相关设置时尝试 CBR。受限 VBR 的码率变更复用已有的关键帧编码器重建流程，同时更新峰值。恒定质量需要 MFT 确认该模式与 QP。Host 按当前码率目标对编码载荷计费，允许最多一秒的突发信用额。若下一帧无法计入预算，Host 在入队前丢弃它，并从 CBR 关键帧恢复。该预算作用于编码载荷，传输层仍执行自身的拥塞控制。 [Media Foundation H.264 编码器](https://learn.microsoft.com/en-us/windows/win32/medfound/h-264-video-encoder)优先硬件允许从 CPU 采集路径上传画面给硬件编码器，仅软件直接创建软件编码器。Viewer 根据实际收到的视频帧显示编解码路径。Windows Viewer 可请求编码器诊断。Host 仅在诊断状态变化时通过已认证控制流发送编码器名称、输出尺寸、帧率上限、配置的码率目标及可确认的码控和 GOP。每条诊断从指定帧序号开始生效，Viewer 按已呈现帧的画质代次、编码格式、硬件标志和尺寸匹配。

### 长 GOP 与会话内网络建议

H.264 与 HEVC 的 SDR 硬编在长 GOP（30、60、120 秒）且码控为自动或 CBR 时，可使用 FFmpeg 9.1 的 QSV 后端。复用 D3D11 的 NV12 转换与缩放，回读到 FFmpeg 的可写输入面，存在显存回读成本。请求每 180 帧发起一次竖向刷新，每轮 30 帧。以 Annex B 的 IDR 与参数集确认独立帧，恢复点 SEI 本身不能解除等待。码率变化需要时沿用重建与强制关键帧流程。QSV 初始化失败回退到 MFT，主流编码运行时失败后本会话停止重试 QSV。AV1、HDR、软件编码及其他码控走原有编码路径。高色度和无损路径各有自己的刷新策略。

另有[可选 Intel 构建与平板对照](benchmarks/INTEL-D3D11.md)，不改变上述默认值。Host 本机环境变量 `RELAXDESK_INTEL_ENCODER` 在相同的 QSV 准入条件下选择 `d3d11`（FFmpeg 直写）、`dynamic`（直写和连续调码率）或 `vpl`（原生 oneVPL）。三者使用采集设备上的 NV12 纹理，按驱动回读的编码尺寸分配，保留原裁剪区域。转换器在这些纹理上直接执行已有的着色器或视频处理器转换。四个纹理槽位由编码会话独占。FFmpeg 通过 `AVQSVContext` 借用会话，持有 AVBuffer 引用时禁止覆盖对应纹理。原生路径同步获取每帧输出，检查时间戳和 Annex B 独立帧，销毁会话后释放纹理。只保证应用层跳过 NV12 回读和再上传，无法从应用层排除驱动内部复制。

`dynamic` 与 `vpl` 在深度 1、无 B 帧的条件下，上一帧输出完成后才允许调整 CBR。初始化关闭 NAL HRD 及 VUI 中的 HRD 参数。调速前读取当前码控、刷新和视频信号参数，保持原缓冲大小，以 `StartNewSequence=OFF` 请求连续重置，回读确认目标。重置被拒绝时保留 Host 现有重建判断。请求独立帧、启动及换路的强制 IDR 规则保持不变。没有配置可选 SDK 的原生库仍可使用原 FFmpeg 回读路径。显式选择新后端但加载或创建失败时回退 MFT。

视频设置协议版本为 7，Host 和 Viewer 需同时升级。初始 `VideoSettings.Refresh` 只能是 `Configured`。连接端根据既有心跳与媒体计数在本地建议 `Weak`（3 秒 GOP，暂停 QSV 渐进刷新）或 `Stable`（120 秒 GOP，尊重原 QSV 开关）。用户确认后通过原有设置请求、应答和关键帧呈现屏障切换。后续自动码率、分辨率或帧率变更保留该模式。建议不修改持久化画质或主机上限。

只累计同一路径且有视频流量的采样窗口。连续 12 秒有明显丢包、高 RTT 或伴随队列压力的延迟时建议短 GOP。连续 30 秒 RTT 不超过 65 ms、丢包估计不超过 0.5%、无明显积压和丢帧且每秒至少 4 帧时建议长 GOP。路径切换、计数回退或采样间隔超过 6 秒会中断累计。提示 20 秒后失效，处理后冷却 60 秒。阈值用于提示，不保证特定链路上一定改善。见[实测和限制](benchmarks/VIDEO-GOP-QSV.md)。

在 Host 的「设置 → 共享画质策略」保存帧率、码率和分辨率上限。修改在新会话生效。Host 在会话开始时读取当前运行账户的 `%LOCALAPPDATA%\RelaxDesk\host-video-policy.json`，并在握手和每次设置确认中报告策略实际限制的字段。可配置的 JSON 字段为 `MaximumFramesPerSecond`（5–144）、`MaximumBitrate`（100,000–100,000,000 bit/s）和 `MaximumHeight`（720、1080、1440 或 2160）。省略字段表示不设该上限。码率上限约束 H.264 编码目标，分辨率上限要求协商画面缩放。所选画面路径无法满足策略时，Host 会在开始传输前拒绝连接。共享端还可启用 `ForceSoftwareEncoder`，或关闭 `AllowH264444`、`AllowRgbLossless`。软件编码策略优先于 Viewer 的硬件偏好。关闭 4:4:4 时仍可协商标准 H.264，并显示策略原因。显式 RGB 无损受到禁用策略时，连接以策略拒绝结束。

Android 可在连接前通过电脑列表的「设置 → 画面模式」选择「原画（RGB 像素无损）」。原画与 Windows RGB 无损共用原始尺寸的 Deflate BGRA 帧格式，支持 TCP/TLS 与 QUIC 数据报。连接端逐帧解压并绘制到 Surface，保留源像素；适应窗口或缩放只影响本地显示。高分辨率和频繁变化的画面会增加带宽。Android 登录页会随软键盘可用高度滚动，密码键盘的完成键可提交登录。

Host 以 64 KiB 写入原画 TCP 帧，沿用 RDM2 帧格式。每次写入推进后重置两秒无进展期限，单帧仍受 20 秒上限约束。原画采集至多保留一个排队的完整帧，以降低慢链路上的重复压缩和陈旧帧累积。

Windows Viewer 支持 GPU 解码与 D3D11 显示；Android 用 MediaCodec 向 Surface 提交。Windows 位图路径按当前分辨率复用 BGRA 解码缓冲，显示中的帧由渲染器持有，未呈现的帧在丢弃时归还。硬件 H.264 编码器缓存四张 NV12 输入表面及其输出视图，收到 Media Foundation 跟踪样本的释放通知后才复用表面。四张表面都在使用时，为该帧创建临时表面。API 提交时间不等于屏幕扫描完成。输入只对当前已授权且显示状态匹配的会话有效，断开时清理按键和鼠标状态。Windows 的权限和桌面边界仍适用。

### Android 原画无损分块

Android 原画与 Host 在密码认证的 TCP 或 QUIC 视频会话中协商 `rgb-tiles-v1`。Host 将普通桌面 BGRA 划为 64×64 块。每个重复块只有在大小和全部字节一致时才引用同一帧的前序块。块复用覆盖至少四分之一像素字节时先编码分块候选。如果该候选已小于逐行 Deflate 的理论下界，直接发送分块结果。其他候选继续比较，逐行输出达到候选大小时提前停止。其余帧沿用逐行 Deflate。Viewer 可独立解码任意完整帧，因此仍可使用最新帧队列，无需在丢帧或切换显示器后恢复跨帧参考。旧版本继续使用逐行 Deflate。

分块大小及像素块复用思路参考 [RFB 的 ZRLE 与 CopyRect](https://www.rfc-editor.org/rfc/rfc6143.html)，线上格式由 RelaxDesk 自行定义。

`rgb-delta-v1` 允许 Android 原画在同一有序 TCP/TLS 视频流上额外协商帧间复用。Host 从当前帧采样少量纹理行寻找整数平移，逐块核对全部 BGRA 字节，引用上一张完整写入的视频帧。只有差分小于独立帧才发送，连续发送至多 30 张差分后发送独立帧。差分绑定参考序号、显示代次和画质代次。Host 在队列出队后选择参考，因此被队列丢弃的采集帧不会成为基准。Android 在视频流中顺序更新参考，即使 Surface 暂不可用。参考失配时等待下一张独立帧。小数像素重采样、渐变和其他颜色变化可以使整块无法复用。

### HEVC 协商与回退

Windows Viewer 成功打开 HEVC D3D11 解码器后，在连接请求中设置可选的 `hevc` 字段。Host 接受时在批准能力列表中同时保留 `h264` 并加入 `hevc`。视频流使用独立的媒体编码 ID，并携带 Annex B HEVC 访问单元。随机访问帧携带 VPS、SPS 和 PPS。Host 在实际采集分辨率初始化硬件编码器。Viewer 在实际分辨率初始化解码器，无法使用时通过已认证控制通道发送带 `hevc` 字段的 `keyframe-v2`，令 Host 在本会话停用 HEVC 并刷新为 H.264 关键帧。普通关键帧请求不会停用 HEVC。Android 在选出支持 HEVC 的硬件 MediaCodec 后使用相同协商，在收到包含 VPS/SPS/PPS 的关键帧后配置 Surface 解码。编解码切换会丢弃旧参考链。Android 解码失败时在原控制连接请求 H.264，并忽略仍在途的 HEVC 帧。

在具备兼容设备的 Windows 上运行 `RelaxDesk.Host.exe --codec-test hevc`，记录 720p 合成画面的编解码耗时及样本画质。双机验收时用标准画面模式确认工具栏显示 H.265，再用旧版对端、仅软件解码或缺少 HEVC 能力的设备复测 H.264。切换显示器或传输分辨率时核对首帧和输入。比较协商结果及切换前后的首帧时间。

### 光标与快捷键路由

双方协商动态光标同步（`PointerSync`）后，Host 复用 DXGI Desktop Duplication 的 `PointerShapeBufferSize` 与 `GetFramePointerShape` 提取光标位图、类型、热点及可见性，仅在光标样式或可见性状态变化时通过控制 TLS 通道发送 `pointer-state-v1`，不在每帧视频元数据重复携带光标位图，也不因纯坐标移动触发多余的视频编码。Windows Viewer 在 GPU（`NativeVideoHost`）和兼容位图（`CpuBitmapRenderer`）两种模式下均通过本机系统 `HCURSOR`（`RemoteSystemCursor`）即时跟随本地鼠标位置，不等待远端回包且不使用远端历史坐标覆盖本地位置；同时按本地与受控显示器的 DPI 比例缩放光标与热点，处理单色（AND/XOR）、掩码彩色与 ARGB 透明光标。遇到 UAC、桌面切换、显示器切换、GDI/WGC 兼容采集、旧版对端或光标异常时自动切换受控态或回退为默认箭头，避免黑框、乱码和双鼠标。实机验证步骤见[远程光标样式同步说明](acceptance/CURSOR-SYNC-VALIDATION.md)。

HDR 使用无光标叠加的 WGC 帧时，Host 从同一交互桌面的 Win32 系统光标读取独立位图，复用 `pointer-state-v1` 的形状与可见性更新。WGC 等待新帧超时时也可以采样光标。若 WGC 只能输出已叠加光标的画面，Viewer 隐藏自己的远程光标，避免重复显示。

Windows Viewer 的显示设置控制主会话窗口的 Windows 组合键归属，可以选择本机、远程电脑或仅在全屏时应用于远程电脑（默认）。拦截物理按键要求已获输入授权，且前台远程画面持有键盘焦点，适用于 GPU 和位图显示。逐屏附属窗口的 Windows 系统组合键归本机，前台的远程画面在点击或滚动前同步已按住的普通修饰键。失焦、切换全屏状态或断开时释放远端按键。按 `Ctrl+Alt+Home` 可打开本地会话菜单，按 `Ctrl+Alt+Break` 可切换全屏。Windows 保留安全组合键，例如 `Ctrl+Alt+Del`。

实机验收可在两台 Windows 机器上使用物理键盘进行。全屏并点击远程画面，依次检查 `Win`、`Win+E`、`Win+D` 和 `Alt+Tab` 仅在 Host 上生效。按住一个已转发的修饰键，使用鼠标将焦点移到本地窗口，再松键并确认两端都没有残留按键状态。检查 `Ctrl+Alt+Home` 打开本地菜单、退出全屏后本机系统快捷键恢复，以及断开后的按键清理。再选「应用于本机」验证全屏时系统快捷键留在本机，选「应用于远程电脑」验证窗口模式下系统快捷键发送到 Host。GPU 和位图显示各验证一次。

## 传输与认证

四种画面的 QUIC 支持、TCP 独立换流票据及首帧约束见[弱网恢复](design/WEAK-NETWORK-RECOVERY.md)。

初始控制连接使用 TCP/TLS。文件、富剪贴板和音频使用独立绑定的 TLS 通道。它们通过会话票据与已认证连接关联，不接受独立的未授权操作。Windows 剪贴板用本机快照标记、内容摘要和文件路径识别远程回显与重复观测，写后序号在关闭剪贴板后确定；文本、HTML 和图片没有产品级大小上限，只有缓冲区和 PNG 字段的工程边界。Windows 双方协商按需文件粘贴时，复制只同步会话内清单，目标通过 OLE 发布虚拟文件。目标首次读取文件流时才在对应的文件 TLS 通道分块拉取内容，Shell 可逐块读取，涉及文件末尾的读取等待 SHA-256 校验。支持异步提取的 Shell 目标可在后台读取。Host 反向拉取使用独立的一次性绑定票据和同一证书，双方文件通道在此模式下仅允许读取已复制的选择。与旧版本连接时使用原有的暂存和 `CF_HDROP` 流程。富剪贴板发生 I/O 断流时，Viewer 改用已授权的文件 TLS 通道查询 Host 当前的文件复制快照。双方协商恢复时，Host 通过控制流发放一次性票据，Viewer 用相同证书指纹重建富剪贴板 TLS，复用原会话授权与剪贴板状态。测试入口和双机步骤见[验收清单](acceptance/CLIPBOARD-WINDOWS-ACCEPTANCE.md)。

Android 后台会话由 RemoteSessionManager 管理，文件任务独立记录到应用私有目录。新端可协商 `durable-upload-v1`，沿用 v2 二进制分块。见[后台会话与上传调度](design/ANDROID-BACKGROUND-UPLOAD-QOS.md)和[上传验收](acceptance/ANDROID-BACKGROUND-UPLOAD.md)。

Android 的上传和下载共用 `FileTransferManager`、任务日志与现有前台服务。用户主动查询当前的 Windows 复制清单，需同时具备 `clipboard.files` 和 `file.transfer` 授权。未协商新能力时沿用单次连接内的文件下载。新版 Android 另行协商 `clipboard-download-v1`，要求持久上传、设备签名身份、文件恢复范围及剪贴板文件授权。沿用已认证的有序文件流，不增加监听端口。

- `send-to-v1` 依赖 `clipboard-download-v1`、Android 客户端及 Host Shell 会话，与目录浏览单独协商。文件工作线程为本轮会话创建随机命名的当前用户专用管道。Host Shell 在用户的 SendTo 目录创建临时快捷方式，拒绝覆盖同名项，退出时核对摘要后清理。助手核对管道服务端进程，Host 核对 Windows 会话、载荷上限、文件权限及本地路径。仅本地管道传递完整路径。
- 控制流的 `send-to-offer-v1` 只携带随机选择标识和条目数。发送清单与剪贴板历史互相独立，每次最多 64 项，只保留 8 批，10 分钟失效。手机按需通过文件通道读取顶层清单。接收时按勾选项固定清单，沿用既有下载凭据、校验与调度。拒绝或关闭预览不会触发下载。详见[右键发送验收](acceptance/ANDROID-SEND-TO.md)。
- `transfer-browse-v1` 依赖 `clipboard-download-v1`。Host Shell 的浏览开关默认关闭，勾选时绑定当前目录的卷、文件标识及创建时间，切换或重置目录即撤销。Host 只对目录身份匹配的已授权会话协商此能力。普通复制下载和上传不隐含目录浏览权限。
- `browse-list` 在授权目录内按规范相对路径列出直接子项，单目录最多 10,000 项，每页最多 64 项。Windows 逐级持有目录句柄，过滤重解析点、隐藏和系统项、剪贴板暂存目录和传输临时文件。文件打开时拒绝硬链接及路径别名。每条文件通道仅保存最近一次列表，刷新时清除旧选择，`browse-pin` 复查已列出的条目身份，并以所选名称为根生成清单。清单独立于随后的浏览和剪贴板变动。后续清单分页、打开及续传仍要求已协商的目录权限。详见[目录浏览验收](acceptance/ANDROID-TRANSFER-BROWSER.md)。
- `download-pin` 只接受当前会话中已复制的顶层选择。主机遍历时排除重解析点，以相对路径、类型、长度、卷及文件标识、创建和修改时间固定清单。每个根最多 10,000 项，`download-page` 每页最多 64 项。任务使用独立随机 256 位凭据并绑定已验证设备，主机保留最多 128 份、合计 50,000 项的内存清单。独立于 8 份剪贴板历史，24 小时未访问、恢复范围清除或 Host 进程退出会失效。
- Android 在私有目录保存清单、任务凭据、已提交条目序号及待发布 MediaStore 行的引用。一个顶层文件夹作为一项任务，空目录也记录在清单中。确认追加任务时，先让当前文件流排空已发送的窗口，再处理清单请求。退出、暂停或连接重建后，按实际待发布文件长度重新计算 SHA-256 前缀。
- `download-open` 复查授权和源文件身份，只能读取已固定清单中的文件。主机校验前缀后按请求偏移发送剩余二进制块。接收端核对完整长度和 SHA-256 后逐文件发布。暂停保留当前部分，完成或取消时尝试通过 `download-release` 释放清单，离线未送达的释放请求由主机超时回收。详见[手机端操作](guides/ANDROID-VIEWER.md)和[下载验收](acceptance/ANDROID-CLIPBOARD-DOWNLOAD.md)。

文件传输使用第二版数据帧，Host、Windows Viewer 和 Android 连接端需配套更新。仍使用会话绑定的独立加密流。控制消息保持长度前缀和 JSON。文件块改用 4 字节小端长度、1 字节标识 0x02、32 字节 ASCII 请求 ID、8 字节小端序号、8 字节小端偏移量和 1 至 65536 字节原始数据。接收端检查长度、序号、请求、偏移和权限，完整文件仍须通过 SHA-256 校验。

收发双方每 4 块确认一次累计偏移，尾批不足 4 块也要确认。初始窗口为 2 批，按确认延迟在 1 至 4 批间调整，最多允许 1 MiB 文件数据在途。暂停和低速等待时，使用当前任务 ID 的单向心跳，不占用确认序列。中断后，锁定源文件保留至多 17 个内存哈希状态，以覆盖接收端可能确认的前缀。Windows 原生 QUIC 仅对文件优先级的流开放 32 个并发发送槽，每槽最多 16 KiB。

Windows Viewer 自动画质模式以视频目标码率的四分之一作为初始文件带宽；传输期间连续低延迟、无新增丢帧时逐步提高上限，发生拥塞时收紧，用户设置的限速仍然有效。Host 从剪贴板反向拉取时以 20 MiB/s 为上限，有 QUIC 统计时根据 RTT 和视频队列丢帧动态调整。

设备 ID 会话通过 HTTPS 目录查找 Host，经透明 Relay 建立固定证书的端到端 TLS 控制连接。Windows 和带原生组件的 Android 可在审批后协商 QUIC DATAGRAM 视频、可靠控制流及平台支持的独立业务流，并保留 TCP/TLS 回退。完整选路、平台支持和验收范围见 [P2P 与 Relay 设计](design/P2P-RELAY-DESIGN.md)。

Host Shell 等待目录注册成功后才接入 Relay。新版中心服务在注册响应中回传 `hostFingerprint`。Host 将此 SHA-256 指纹纳入后续心跳和 Relay 接入的签名。中心服务对已签名但指纹冲突的请求返回 HTTP 409，不续期也不发放接入票据。旧进程收到冲突后继续按原指纹重试，不自动覆盖新登记。租约首次绑定指纹后，未携带指纹的旧版请求不能抢占该租约。登录前代理仍须持有与当前指纹一致的有效委托。

同一设备更换证书时，中心服务在公开新指纹前撤销旧的 Relay 通道、待接入票据和会话。同一指纹再次注册保留现有通道。旧服务器未回传指纹时，Host 每 30 秒重新提交带指纹的注册，Relay 仍使用旧协议。完整保护需要同时升级中心服务和 Host。Viewer 的首次确认和已保存的信任独立于目录，目录变更不会自动更新已验证指纹。

如设备 ID 查询结果与 TLS 证书不一致，先在目标 Host 的“登录设置”核对完整指纹，再检查是否有多个实例使用同一个目录身份发布不同证书。确认目标实例并重新开启共享后，在 Viewer 重新查询并选用设备。可用 `dotnet run --project src/RelaxDesk.Tests -c Release -- --device-directory` 复测换证、续期和 Relay 票据失效。

Windows Viewer 的设备库复用 `ViewerPreferences`、直连地址及 Relay 路由模型。设备记录与版本化 JSON 一起原子替换，损坏时读取有效备份，密码通过每条配置的随机标识从当前 Windows 用户的 Credential Manager 读取。设置、设备和最近连接仅保存在本机。

Windows Viewer 和 Android 各自保存一份显式的 Relay 服务器清单（HTTPS 来源、ServerId、证书指纹和代理选择），旧版单服务器设置和已保存设备引用的服务器在首次加载时迁移并去重。添加服务器时验证服务器身份和证书；设备查询窗口只从清单中选择服务器，不在每次查询时重新填写地址。两端显示的本机授权状态来自 `POST /v1/viewer/status`：它沿用 Viewer 长期密钥的挑战—签名证明，只返回请求密钥自己的 `active`、`inactive` 或 `revoked` 状态及服务器 ID。网络失败、服务器 ID 不符或旧服务器不支持时显示“无法确认”，不会当作未激活。授权状态按服务器和本机密钥分别查询；只查询当前选中的服务器，在打开、切换服务器、激活成功和应用返回时刷新，不全局轮询；撤销仍以服务器记录为准。

「导出连接」生成版本化的 `.relaxdesk.json`，包含路由、设备用户名、显示与连接偏好及可用的 Host 指纹。密码、私钥、凭据标识、目录服务器证书指纹和本地登录历史保留在原电脑。导入时需输入从 Host 或其管理员取得的 SHA-256 指纹，并与文件中提供的值比对。导入创建一条新设备配置，后续通过现有流程认证和连接。可用 `RelaxDesk.Viewer.exe --connection-file-contracts` 检查格式、数据边界和指纹校验。

直连状态探测在已有控制端口完成 TLS 和固定的 `host-status-v1` 往返。Host 在密码认证、会话授权、附件路由和采集之前应答固定的 `host-reachable-v1`，随后释放连接。探测沿用 Host TLS 接入限额，每次最多 3 秒，Viewer 同时最多执行 4 个探测。设备 ID 使用目录 HTTPS 租约与已保存指纹比对，沿用现有 Relay/P2P 选路模型。

新版 Windows 双方通过会话审批协商图片按需传输。富剪贴板流同步短期图片标识，目标通过 Windows 延迟渲染登记 PNG 与 DIBV5。应用读取任一格式时，目标通过同一已授权的 TLS 剪贴板流请求当前图片，后续格式复用已拉取的字节。图片响应不进入输入队列，源内容替换后不再提供旧标识，剪贴板所有者结束时不会为未读取的通知主动下载。旧版沿用当前即时传输格式。

当前连接使用密码与设备私钥证明、证书固定和首次设备授权。受信任设备仍需有效密码；设备可撤销。Host 同时只允许一个控制会话。详见[连接安全](guides/SESSION-ADMISSION.md)。

Windows Viewer 与 Host 协商 `video-pause-v1` 后，通过已认证控制通道发送带递增序号的暂停或恢复请求。主窗口和所有依赖主视频流的分屏都最小化时暂停主视频，独立显示流按各自窗口暂停。Host 暂停受影响的帧采集、编码和发送，保留已打开的资源以便恢复。恢复沿用当前画质，从新采集的关键帧或独立帧开始发送。QUIC 视频保活继续发送，系统声音和已获授权的麦克风沿用现有通道。Windows 播放端在暂停期间按音频时钟播放，恢复视频提交后重新锚定音画同步。与旧版 Host 连接时沿用原来的发帧行为。

系统音频支持会话审批后协商 PCM 或 Opus，并在可用时优先使用与视频共用的 QUIC Datagram。协议、缓冲、路径和打包细节见[系统音频传输与播放](guides/SYSTEM-AUDIO.md)。

独立的麦克风采集与 Opus 回环验证见 [麦克风重定向](design/MICROPHONE-REDIRECTION.md)。虚拟设备的读端隔离与驱动签名仍需验收。

## 服务与 Windows 权限

普通桌面共享运行在用户交互会话。系统服务是独立的可选部署，维护通过明确的管理员授权执行。已批准的共享可经 broker 在相同活动 Windows 会话中启动受保护的 SYSTEM 输入辅助进程；网络、媒体和 UI 不提升。辅助进程通过会话绑定、双向身份验证的独立输入/画面本机 IPC 接收输入并提供 UAC 画面，使用专用 OS 线程处理桌面关联，断开时释放输入并退出。普通桌面保留 Host 的 GPU 采集；只有当前未锁定会话的 Winlogon 桌面且前台程序为受保护的 Windows consent.exe 时，才允许辅助进程采集和注入 UAC 输入。屏幕锁定、未知桌面、无法验证锁定状态或非 UAC 前台均不获得此授权。

服务画面为有界原始 BGRA 本机帧，Host 继续使用现有编码与 TLS/媒体通道发送。每次桌面变化更新本机输入 epoch，并复用网络显示代次屏障：清理旧输入、废弃旧帧、发送新代次、等待 Viewer 配置和实际呈现新画面后才接收对应输入。切换前排队的输入不重放到新桌面。安全桌面采集限制为 10 FPS，返回 Default 重建原 GPU 管线；不将此基线描述为性能优化结果。

```mermaid
sequenceDiagram
    participant D as Windows 桌面状态
    participant EI as ElevatedInput (SYSTEM)
    participant H as Host 会话
    participant V as Viewer

    D->>H: 切换至 Winlogon 安全桌面 (前台 consent.exe)
    H->>H: 递增本机输入 epoch 与网络显示代次
    H->>EI: 清理旧桌面按住的键鼠状态
    H->>H: 废弃旧代次视频帧，暂停旧输入注入
    EI->>H: 以 10 FPS 上报有界 BGRA 安全桌面帧
    H->>V: 发送新显示代次配置与关键帧
    V->>V: 丢弃旧代次帧，配置视口并呈现首帧
    V-->>H: 回报新显示代次已呈现
    H->>EI: 按预约顺序注入新代次输入
    D->>H: 返回 Default 普通桌面
    H->>H: 递增 epoch，清理输入并重建 GPU 采集管线
```

Host 在输入授权和显示代次校验期间预订管理员输入管道的写入顺序，退出锁后异步等待传输。取得写入权时再次检查授权和桌面 epoch。显示选择与同一次输入共用一次写入预约，确保随后的按键释放消息遵守管道顺序。服务不接受客户端指定的程序路径或会话 ID。管理员权限不等于能控制任何安全桌面，Session 0 也不等于用户桌面。

锁屏、UAC 安全桌面和管理员窗口具有单独的访问限制。不能据服务已安装推断远程登录、UAC 控制或重启后自动共享可用；支持范围与待验证项见[路线](ROADMAP.md)及[服务说明](guides/SERVICE-SETUP-UI.md)。

显式开启[开机访问](design/UNATTENDED-ACCESS.md#登录前访问与桌面接续)后，登录前的受限 LocalService 进程处理局域网登录连接及显式启用的设备 ID 中继。Broker 独立复核授权及设备签名，控制台 Worker 只在经核实的登录桌面采集和输入。登录完成后释放该连接，授权账户中的可见 HostShell 重新建立普通共享。启用接续时，Windows 和 Android Viewer 在原窗口固定直连地址或中继目标与证书，携带开机授权 ID 重新认证。普通 Host 复核设备信任、授权账户和已解锁的物理控制台后批准新会话。

采集与呈现的计时口径见[性能基准](BENCHMARKS.md)。

Windows Server 管理员账户（包括本机内置 Administrator、域 Administrator 及其他高权限交互式管理员令牌）可以直接安装并从当前交互会话发起共享。界面为网络 Host 创建同一登录会话的中等完整性受限令牌，将令牌所有者与默认 DACL 调整为当前用户并保留登录 SID，管理员组在子进程中为仅拒绝，Host 启动时仍执行自己的权限检查。现有系统服务继续负责经授权的高权限输入，详见[系统服务设置](guides/SERVICE-SETUP-UI.md)。
