# RelaxDesk 与 MSTSC 功能对照

RelaxDesk 默认共享当前物理桌面。MSTSC 连接 Windows 的 RDP 会话，具体选项受系统版本与策略影响。这里对比用户可选的配置。性能比较按[双机测试方法](../acceptance/PHYSICAL-ACCEPTANCE.md#mstsc-对齐双机复测)单独进行。

| 使用场景 | MSTSC | RelaxDesk |
| --- | --- | --- |
| 登录 | Windows 远程桌面账户 | Host 登录信息、证书指纹、设备证明和授权 |
| 连接管理 | `.rdp` 文件 | 设备库、`.relaxdesk.json` 导入导出、设备 ID |
| 显示 | 远程分辨率、缩放与多显示器 | 切换物理屏、并集画布或逐屏窗口，按窗口大小调整传输分辨率 |
| 画质 | 连接速度与视觉效果 | 标准画质优先 H.265，回退 H.264。另有 [4:4:4 和 RGB 无损](../guides/RGB-LOSSLESS-SETTINGS.md) |
| 输入 | Windows 组合键归属 | [组合键归属、输入法提交和多屏映射](../guides/INPUT.md) |
| 文件和声音 | 本地资源重定向 | 双向剪贴板和文件粘贴、系统声音。[麦克风](../design/MICROPHONE-REDIRECTION.md)有独立部署限制 |
| 跨网 | RDP 网关 | 直连、虚拟组网、P2P、Relay 或 TCP 转发 |
| 诊断 | 连接质量和事件日志 | 连接信息、协商结果、编解码路径、诊断包 |

## Viewer 画面设置

档位写入帧率、码率、分辨率上限和编码、解码与渲染偏好。自动画质在运行时使用这些上限。手动修改档位参数会转为「自定义」。[档位映射](../../src/RelaxDesk.Windows/Connection/VideoExperiencePresets.cs)

| 档位 | 编码 | 编码器 | H.264 4:2:0 码控 | 帧率 | 目标码率 | 分辨率上限 | 自动画质与呈现 |
| --- | --- | --- | --- | --- | --- | --- | --- |
| 办公（默认） | 标准画质，自动协商 | 自动 | 自动 | 30 | 8 Mbit/s | 原分辨率 | 自动画质开启，GPU 呈现 |
| 文字清晰 | H.264 4:4:4，缺少可用的 FFmpeg 时用 4:2:0 | 自动 | 自动 | 30 | 16 Mbit/s | 原分辨率 | 自动画质关闭，优先 GPU 呈现 |
| 视频流畅 | 标准画质，自动协商 | 优先硬件 | 峰值受限 VBR | 60 | 30 Mbit/s | 原分辨率 | 自动画质关闭，GPU 呈现 |
| 省流 / 弱网 | 标准画质，自动协商 | 自动 | 自动 | 15 | 2 Mbit/s | 720p | 自动画质开启，GPU 呈现 |
| 兼容模式 | H.264 4:2:0 | 仅软件 | CBR | 30 | 6 Mbit/s | 1080p | 自动画质关闭，软件解码与位图呈现 |

文字清晰档位的码率值用于 4:2:0；4:4:4 使用 FFmpeg 的 CRF。档位保留已选的垂直同步和缩放过滤偏好。

标准画质自动协商 H.265 或 H.264。实际编码、解码和呈现路径以「连接信息」为准。

### 多显示器

- Windows Viewer 按设备记住最近一次成功显示的手动选择。重新连接时仅在当前 Host 授权范围内按物理显示器标识恢复。显示器缺失、替换或不在当前授权范围内时，保留 Host 的初始选择。
- 「所有显示器」在混合 DPI 或旋转的布局中沿用物理像素画布，菜单提示可切换到单独的显示器。
- Windows Viewer 的 GPU 和兼容位图渲染均可从显示器菜单打开逐屏窗口。超出单帧上限的布局使用独立媒体流。

## Host 策略和回退

Host 的视频设置可限制连接端请求。媒体会话在 Host 进程中读取当前用户的本地策略，并在 Viewer 回显生效值。

| 项 | 默认 | 说明 |
| --- | --- | --- |
| 最大帧率 / 最大码率 / 最高分辨率 | 不限 / 不限 / 原分辨率 | 限制连接端请求并显示原因 |
| 允许的编码器 | 自动（硬件优先） | 可强制软件（驱动有问题的主机） |
| 允许的编码族 | 4:2:0 + 4:4:4 + 无损 | 可关闭 4:4:4 |
| 会话超时 | 关闭 | 会话总时长和输入空闲时间可分别设置为 0–1440 分钟，0 表示关闭 |

在 Host 的「会话超时」中保存设置，重启共享后生效。环境变量 `RELAXDESK_MAX_SESSION_MINUTES` 和 `RELAXDESK_IDLE_SESSION_MINUTES` 优先于对应的已保存值。

会话从最终批准时开始计时。Host 接受远程输入或将输入成功转交给系统工作进程时，空闲计时归零。媒体、心跳、文件传输和本地输入均不影响计时。到期后 Host 清理会话，Windows 和 Android Viewer 显示原因并停止自动重连。

### 协商字段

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

### 限制与回退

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

### Media Foundation 参数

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
| slice 大小 | `CODECAPI_AVEncSliceControlMode/Size` | 保留编码器默认分片 |

## 网络策略

部署时可在启动 Host 界面前设置 `RELAXDESK_QUIC_PORT_RANGE`，例如 `48201` 或 `48201-48208`。默认由系统分配。指定范围后，QUIC 媒体监听从低到高尝试，端口全部占用时 Auto 模式仍可走 TCP。范围只约束 Host QUIC 媒体监听，ICE 和其他连接仍按各自的端口机制运行。可用 Host 的 `--quic-port-range-contract` 验证原生监听。

可用 `RELAXDESK_QUIC_DSCP` 为 Host 发送的 QUIC 媒体连接设置 0–63 的 DSCP，未设置时沿用系统默认。此设置对该 QUIC 连接的全部出站包生效，包含复用的可靠流。MsQuic 拒绝设置时记录诊断并继续会话。

## 未测试

- 低端处理器的 1080p30 与 1080p60 软硬编对照，不同驱动的滚动文字、灰阶和 HDR 高光表现。
- 4:4:4 在实际带宽限制下的首帧、短 GOP、关键帧峰值、六线程负载和参考丢失恢复。RGB 整帧与差分分块的首帧、刷新和滚动延迟。
- 混合 DPI、旋转与双 4K 独立流的指针映射、读回和显示同步。不同 GPU 驱动的垂直同步、故障回退与资源释放。
- 真实链路上的自适应画质、拥塞控制、DSCP 与 QoS，干净账户安装后的 Host 策略。扩展 HEVC 兼容范围和 AV1 的双机、授权评估。
- [同场拍摄输入响应](../acceptance/PHYSICAL-ACCEPTANCE.md#mstsc-输入到发光采样)和持续办公负载对照。
