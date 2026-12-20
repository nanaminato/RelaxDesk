# 桌面文字画质与像素保真

## 1. 目标

保留小字号文字、彩色细线与表格的边缘。检查时保持 Windows 的 ClearType 设置不变，以相同缩放、码率和滚动速度比较结果。同步检查 CPU 读回、帧率、延迟和资源回收。

## 2. 定位画质损失

| 阶段 | 典型现象 | 比较方法 |
| --- | --- | --- |
| 采集 | 中性文字左右边缘有不同颜色的子像素 | 以原始 BGRA 桌面为基准 |
| 转换 | 4:2:0 的四个像素共享色度，细线褪色、黑字周围出现彩边 | 检查编码前的 NV12 往返图，比较奇偶坐标的笔画 |
| 编码 | 翻页后最后一个运动帧量化误差较大，桌面静止后仍模糊 | 比较运动结束时与精修结束后的同一区域 |
| 呈现 | 窗口适配时笔画变软或出现光晕 | 在相同位置分别比较解码结果、1:1 画面和缩放后的视口 |

## 3. 文字清晰度与编码策略

### 3.1 像素对齐与缩放

- **设计**：在 `renderer.cpp` 中使用自定义 D3D11 像素着色器替代笼统的 `VideoProcessorBlt`（保留 `VideoProcessorBlt` 作为老旧驱动不支持平面 NV12 SRV 时的自动回退）：
  - **色度重建与空间缩放彻底解耦**：先在源分辨率下完成亮度引导双边色度重建，再执行视口空间采样。
  - **精确 1:1 像素直通**：当 `view.source_width == view.destination_width && view.source_height == view.destination_height`（`Zoom == 100`）时，着色器走精确整数坐标 `Load` 分支，避免额外插值。
  - **防振铃钳位双三次缩放（Anti-Ringing Clamped Catmull-Rom）**：当处于 `Fit`（`Zoom == 0`）或任意缩放比例时，采用 16-tap 双三次 Catmull-Rom 核，并以局部 $2\times 2$ 邻域极值 `[minNbr, maxNbr]` 钳位输出，保留笔画边缘并限制光晕。
  - **WPF 兼容路径对齐**：在 `ViewerWindow.xaml` 与 `ViewportInput.cs` 中确保物理像素取整与 `NearestNeighbor`（1:1 时）/ 高质量缩放协同。

### 3.2 NV12 转换与色度重建

- **核心机制**：
  1. **编码端 `ps_encode_y` + `ps_encode_uv`（D3D11 直接绑定 `NV12` 平面 `R8_UNORM` 与 `R8G8_UNORM` RTV）**：
     - Y 平面严格执行 1:1 全分辨率 BT.709 Limited Range 转换，保留全分辨率亮度细节。
     - UV 平面以 5-tap 水平窗口计算局部色度向量相干度 $\text{coh} = \frac{\|\sum_{i=-2}^{2} \mathbf{c}_i\|}{\sum_{i=-2}^{2} \|\mathbf{c}_i\|}$。中性黑/灰字两侧的反对称红蓝 ClearType 偶极子正负抵消（$\text{coh} < 0.28$），自动平滑衰减伪色度，从源头阻止 $2\times 2$ 网格渗色；而真实彩色文字/图标色相一致（$\text{coh} > 0.62$），不仅完整保留色度，还获得前景饱和度加权 $w = 1 + 20 \cdot \text{keep} \cdot \|\mathbf{c}\|$，防止 1px 彩色笔画被背景冲淡。
     - **跨平台收益**：因为优化发生在生成标准 NV12 表面阶段，**Android `MediaCodec` (`LiveAvcDecoder`) 客户端无需修改着色器即可解码标准码流**。
  2. **解码与渲染端亮度引导双边色度重建（Luma-Guided Bilateral Chroma Upsampling）**：
     - 在 `renderer.cpp`（GPU 直出 SwapChain）、`codec.cpp` `gpu_pixels`（硬件解码供 WPF 兼容渲染）及 `nv12_bgra`（CPU 软件解码回退）中统一采用亮度引导双边权重 $w_k = w_{\text{spatial},k} \cdot \frac{1}{1 + (\Delta Y_k / 14)^2}$，比较目标像素全分辨率亮度 $Y$ 与相邻 4 个 $2\times 2$ UV 块对应平均亮度 $\bar{Y}_k$。当跨越黑白笔画边界（$\Delta Y \gg 14$）时权重迅速趋近于 0，彻底阻断色度跨边缘渗漏。
     - 针对 `CLSID_CMSH264DecoderMFT` 输出纹理数组（`ArraySize > 1, subresource > 0`）且可能不含 `D3D11_BIND_SHADER_RESOURCE` 标志的硬件特性，`renderer.cpp` 与 `decoder_context` 自动检测纹理绑定标志：若可直接绑定则创建 `TEXTURE2DARRAY` 切片平面 SRV；否则通过 GPU 内部 `CopySubresourceRegion`（耗时 `< 0.08 ms`，**零 CPU Readback**）拷贝至单一切片缓存 NV12 SRV 纹理后再执行着色器采样。

### 3.3 编解码能力

按实际分辨率探测硬件编解码器。Windows 的 [H.264 4:4:4 与 RGB 无损](../guides/RGB-LOSSLESS-SETTINGS.md)分别检查软件依赖和传输能力。

### 3.4 静态精修

运动画面转为静止后，Host 可复用缓存帧做有限次精修。新画面、代次变化或达到上限时结束。仅移动指针时避免重复编码。丢包时仍可通过 `keyframe-v2` 请求独立帧。

### 3.5 无损区域补偿

`RegionCompensationProtocol` 是内存原型。局部 BGRA 补丁需要额外读回、压缩和合成，不能写入解码器内部参考帧。应先评估增量带宽、GPU 同步与 Android Surface 的合成开销。

## 4. 混合媒体传输协议设计规范（阶段 B：`region-v1`）

遵循“重大协议变更前先提交设计文档”的要求，定义与现有 `MediaProtocol`、多显示器世代（`DisplayGeneration`）、视频设置世代（`VideoGeneration`）及 GPU 渲染器严密协同的混合传输规范：

### 4.1 能力协商与通道复用

1. **握手协商**：Viewer 在 `Hello` 控制包的 `Capabilities` 数组中除 `["h264", "deflate"]` 外可选声明 `"region-v1"`（Android `LiveAvcDecoder` 默认不声明，自动保持纯 H.264 4:2:0 流）。Host 取交集后在 `Approved` 包 `Capabilities` 中回显 `"region-v1"`。
2. **传输通道选择**：
   - H.264 主视频流继续走低延迟 QUIC Datagram 或 TCP/TLS 媒体流，保持 `MediaCodec.H264 = 2` 包头不变。
   - 无损区域补偿包（`RegionCompensationPacket`，`RDR1` 格式）仅在**桌面静止精修阶段（Static Settle）**生成，要求可靠有序送达，通过现有可靠媒体流扩展帧类型 `MediaCodec.RegionPatch = 3`（仅当 `"region-v1"` 已协商时允许通过 `MediaProtocol` 校验，未协商对端收到立即视为协议违例断开）。

### 4.2 Host 端零运动开销按需触发策略

1. **运动期纯 GPU H.264**：在窗口拖拽、滚动、视频播放或脏区面积超过全屏 `25%` 时，Host 仅运行纯 GPU `DXGI -> HLSL NV12 -> H.264` 管线，**CPU Readback 严格为 0**。
2. **静止期局部脏区提取**：
   - 当桌面连续静止达到 `120 ms`（2–3 个采集周期无新帧），且最近一次桌面更新以来累计合并 `PlanTiles(dirty, w, h, tileSize: 64)` 的像素面积 $\le 25\% \times W \times H$ 时：
   - 原生层通过专用局部回读接口将合并后的 Tile 矩形经 `CopySubresourceRegion` 拷贝至小型复用 Staging 纹理（上限 `MaxTotalUncompressedBytes = 4 MiB`），避免全屏 8.3 MiB 拷贝。
   - 编码为 `RDR1` 报文，严格绑定 `(DisplayGeneration, VideoEpoch = activeVideo.Generation, BaseFrameSequence = sequence, RegionVersion)`。

### 4.3 Viewer 端双层 GPU 合成模型（不污染 H.264 参考帧）

由于硬件 H.264 解码器输出的 `ID3D11Texture2D` NV12 切片属于解码器内部 DPB（Decoded Picture Buffer）参考帧池，严禁外部直接覆写，Viewer 端采用**双层只读合成架构**：
1. **底层（Base Video Layer）**：`D3D11Renderer` 正常持有最新硬件解码的 `GpuVideoFrame`（NV12），由 `ps_render` 执行亮度引导双边重建。
2. **稀疏覆盖层（Lossless BGRA Overlay Texture + Mask）**：
   - 维护一张与桌面同尺寸的 `DXGI_FORMAT_B8G8R8A8_UNORM` 默认用法纹理 `overlayTex` 与 Tile 有效位掩码缓冲区。
   - **世代失效规则**：每当收到新的 H.264 视频帧（`sequence > BaseFrameSequence` 或分辨率/`DisplayGeneration`/`VideoGeneration` 变化），立即在 O(1) 时间内清空有效 Tile 掩码（无需清空整张 GPU 纹理），保证新视频帧永远优先呈现，绝不残留旧补丁。
   - 当收到合法的 `RDR1` 补丁且其 `BaseFrameSequence == 当前保留帧序号` 时，先对有效掩码内的 `MoveRects` 执行 `CopySubresourceRegion` 移动，再通过 `UpdateSubresource` 仅上传脏块 BGRA 数据并置位对应 Tile 掩码。
   - `ps_render` 在采样源坐标 `sp` 时若命中有效无损 Tile 掩码，直接读取 `overlayTex.Load(int3(sp, 0))`，否则读取双边重建后的 NV12 像素，最后统一叠加独立硬件光标层 `pointer(...)`。

---

## 5. 可量化测试体系与物理验证边界

### 5.1 全阶段可复现测试矩阵 (`--text-quality-suite`)

在 `RelaxDesk.Viewer` 中构建完整的自动化桌面文字画质评测套件：
1. **真实 Windows ClearType 桌面采样与渲染源**：
   - 使用 Win32 GDI `CLEARTYPE_QUALITY` 与 WPF DirectWrite 渲染高密度真实办公桌面（中文网页 `Microsoft YaHei UI` 10/12/14/16/20px 含复杂笔画字、Office 1px 细网格红黑财务报表、VS Code 深色/浅色 `Consolas` + 中文注释代码窗口）。
   - 同时执行真实桌面采集探测（`DxgiCaptureBackend` / `GdiCaptureBackend`），忠实记录运行环境会话与桌面隔离状态（如非交互沙箱桌面 `exebox-*` 下 `DuplicateOutput` 返回 `0x80070005 E_ACCESSDENIED` 的诊断结果，绝不伪造物理捕获结论）。
2. **同一帧四阶段全链路落盘**：
   - `01_capture_source_bgra.png`：原始采集 / ClearType 渲染 BGRA 帧；
   - `02_color_converted_nv12.png`：经编码端色彩转换生成的 NV12 阶段还原图（直观隔离色彩子采样损益）；
   - `03_decoded_output_bgra.png`：经 H.264 编码 + 解码重建后的帧；
   - `04_final_rendered_viewport.png`：经客户端 `D3D11Renderer`（含视口缩放）渲染至 SwapChain 后缓冲区的最终画面。
3. **多维度测试矩阵与核心指标**：
   - 覆盖 `DeflateBgra`、硬件 H.264（GPU 渲染 / CPU 读回）、软件 H.264、`RDR1` 区域无损补丁，以及优化前后 A/B 对比；
   - 覆盖多种分辨率与 DPI（`1280x720@96dpi`、`1920x1080@96/120/144dpi`、`2560x1440@144dpi`）、缩放比例（`Zoom=100` 1:1、`Zoom=0` Fit、`Zoom=125/150/200`）、字号（`10px–20px`）与码率（`2 / 4 / 8 / 16 Mbps` 及动态切换后静态精修 0 vs 6 帧）；
   - 量化统计：**中性文字异常彩边均值与异常像素数（`NeutralBleedMean` / `NeutralBleedOutliers` / `DarkCoreSat`）**、**亮度误差与 PSNR（`LumaMae` / `LumaPsnrDb`）**、**色度与彩色语法字误差（`ChromaMae` / `ColoredSyntaxErr`）**、**水平笔画边缘清晰度保持率（`EdgeSharpnessRatio` / `MeanHorizontalEdgeError`）**，并输出 **8 倍最近邻像素网格局部放大对比图**。

### 5.2 未测试

真实桌面的 DXGI 采集、高分辨率 LCD 子像素观感和 Android MediaCodec 最终呈现效果。分别比对采集原图、转换中间帧、解码画面与实际屏幕。
