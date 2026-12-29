# HEVC Main10 4:2:0 HDR

## 何时启用

在自动或 HEVC 模式下，双方都允许普通 HEVC、Viewer 能在当前显示器输出 HDR、Host 正在捕获 HDR 桌面且可硬件编码 Main10 时，默认优先尝试 HDR。最终以收到的帧和 Viewer 状态栏为准。协商成功只表示允许尝试。

Android 在「设置 → 连接与媒体 → HDR 显示」可选择「强制 SDR 映射」。新连接将跳过 HDR 探测和请求，保留普通 HEVC 及其他原有编码选择。Host 使用现有 SDR 色调映射，不改变 Windows 显示设置。此偏好保存在本机，切换画质预设时保留。

连接中也可在「画质」打开「强制 SDR 映射」并点「应用」，已协商 HDR 的会话会请求 SDR 关键帧。关闭后需重新连接才能恢复自动 HDR。画质面板显示的是最近呈现帧的 HDR 或 SDR 状态。

仅支持标准硬件视频路径。SDR 桌面、软件编码、受保护的安全桌面回退、4:4:4、原画和混合文字增强继续使用原有路径。没有 AV1 HDR、动态元数据或虚构的母版亮度信息。要重新探测连接时不支持的设备，或重试本次会话已拒绝的 HDR，请重新连接。

## 握手与帧

- 沿用媒体设置协议 v5。Viewer 在请求普通 HEVC 时可附加 `HevcHdr=true`，Host 在批准包中单独确认。字段缺省为 false。任一端为不认识该字段的兼容旧版，结果为 SDR。不放宽原有协议版本或编解码器检查。
- RDM2 帧头长度不变。偏移 8 的小端 flags 使用位 2（掩码 `0x04`）标识 HDR。只能用于已协商、宽高为偶数的硬编 HEVC 帧。每帧携带标志，切换必须从关键帧重新配置解码器。SDR 保持原有格式。
- Viewer 检测到 HDR 解码、呈现或显示能力问题时发送带 `HevcHdr=true` 的 `keyframe-v2`，表示本次会话停用 HDR 并请求新关键帧。此消息保留普通 HEVC 能力。Viewer 丢弃仍在途的 HDR 帧。Host 重新按原有优先级选择 SDR 编码器，编码端 Main10 初始化失败或码流校验失败也可直接触发该回退。

## 像素与色彩

1. Host 从 Windows Graphics Capture 保留线性 scRGB FP16 纹理，1.0 对应 80 nit。另保留原有 SDR 色调映射结果用于兼容路径。启用 HDR 会增加 GPU 纹理和复制开销。
2. GPU 将原始线性画面转换为 BT.2020、ST 2084 PQ、BT.2020 非恒定亮度 Y′CbCr，以有限范围 P010 送入硬件 HEVC Main10 编码器。亮度范围 64–940，色度范围 64–960。
3. Host 检查 Annex B 关键帧 SPS 的 profile、4:2:0、双分量位深和 VUI。仅对本机已生成 PQ 的 P010 输入，在驱动明确标记有限范围但漏写色彩描述时补入 9/16/9 并重新校验。遇到冲突值、未支持的 SPS 结构或无法确认格式时回退。接收端只校验，不修补。
4. Windows Viewer 硬解到 P010，着色器逆转换为线性 scRGB，使用 FP16 交换链交给系统合成。Android Viewer 检查当前屏幕 HDR10 能力与硬件解码器 HDR profile，配置 MediaCodec 的色域、传递函数、范围和 Surface，并检查输出格式。

```mermaid
flowchart LR
    WGC["WGC HDR 捕获 (R16G16B16A16_FLOAT)"] --> LHDR["linear_hdr (retain_hdr 跳过实时 SDR 转换)"]
    LHDR -->|"BT.2020 + ST 2084 PQ"| P010["有限范围 P010 输入"]
    P010 --> ENC["硬件 HEVC Main10 编码器"]
    ENC --> VUI{"SPS / VUI 校验"}
    VUI -->|"通过 (RDM2 flags 0x04)"| NET["加密视频通道"]
    VUI -->|"不支持或冲突"| FB["回退 SDR 关键帧"]
    NET --> WIN["Windows DXVA 硬解 (P010 Texture2DArray)"]
    NET --> AND["Android MediaCodec (HDR10 Surface)"]
    WIN -->|"零拷贝 video_hdr_ps_arr 逆转 PQ"| SCRGB["FP16 scRGB 交换链呈现"]
    WIN -.->|"解码或显示异常"| KEY["发送 keyframe-v2 (HevcHdr=true) 停用 HDR"]
    AND -.->|"设备切换或解码失败"| KEY
    KEY --> FB
```

## 复验

在 Windows 交互桌面构建 Release 原生库和对应项目后运行。前两项为协议及状态测试。后三项需要可用的 GPU 和编解码器，最后两项还需要已开启 HDR 的桌面。

```powershell
dotnet run --project src/RelaxDesk.Tests -c Release -- --core
dotnet run --project src/RelaxDesk.Android.Tests -c Release
dotnet run --project src/RelaxDesk.Smoke -c Release -- --hdr-main10
dotnet run --project src/RelaxDesk.Smoke -c Release -- --hdr-local
dotnet run --project src/RelaxDesk.Host -c Release -- --hdr-producer-probe
```

- 使用 0、80、203、1000、4000 nit 中性阶梯检查编码和解码。Windows 本地探针只在测试窗口呈现合成阶梯。交换链回读反映系统合成前的数值，屏幕实际亮度需要仪器验证。
- Host 探针通过同一生产循环撤销 HDR 许可。预期先输出 Main10 PQ，随后是普通 HEVC 关键帧，同一个解码器包装对象从 P010 切至 NV12。
- 双机验收时，分别用新版 Windows 和 Android Viewer 连接开启 HDR 的 Host，确认状态栏、亮部阶梯、彩色画面和文字。移动 Windows 窗口至 SDR 屏、关闭 Host HDR、切换 Android 显示设备，确认回退后无需重连即可继续操作。检查断流、黑屏、偏色和光标。
- 分别用新 Host 配旧 Viewer、旧 Host 配新 Viewer、两端新版配 SDR 显示器。预期不发送 HDR 标志，普通 HEVC 或其他原有 SDR 编码可用。再覆盖不支持 Main10 的硬件与强制软件编码。按相同场景和分辨率单独测量延迟、带宽及 GPU 占用。
