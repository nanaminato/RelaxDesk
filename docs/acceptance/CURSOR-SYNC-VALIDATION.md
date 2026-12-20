# 远程鼠标动态样式同步与 Windows 实机验证

## 设计概述

RelaxDesk 在 Windows 被控端（Host）与连接端（Viewer）之间通过独立的控制消息通道同步远程鼠标样式与可见性，同时保留控制端本地硬件/系统光标移动：

1. **DXGI 光标采集与状态去重**：Host 优先复用现有 DXGI Desktop Duplication 管线，通过 `PointerShapeBufferSize`、`GetFramePointerShape` 及 `PointerPosition.Visible` 获取光标位图、热点与可见性。`PointerSyncTracker` 仅在光标形状、热点、类型或可见性发生变化时生成 `pointer-state-v1` 更新；单纯的坐标移动（`PointerX` / `PointerY`）不触发消息发送，也不再触发多余的视频帧编码。
2. **独立于视频流与编解码**：协商 `PointerSync` 后，光标更新经由低延迟 TLS 控制通道独立发送，视频帧元数据不再重复携带光标位图；画面完全静止或视频处于低帧率档位时，光标样式依然即时更新。
3. **控制端渲染与格式支持**：Viewer 在 GPU（`NativeVideoHost`）和兼容位图（`CpuBitmapRenderer`）两种模式下统一通过 `RemoteSystemCursor`（Win32 `CreateIconIndirect` + `SafeHandle`）设置本机系统光标，不向画面叠加远端历史坐标光标，避免回跳与双鼠标。支持普通箭头、手型、单色（`AND`/`XOR`）与掩码彩色（`MaskedColor`）文本光标、窗口尺寸调整、移动、禁止、自定义 ARGB 透明光标、全透明光标（零 RGB 防黑框/反色框）及显式隐藏状态。
4. **DPI、多显示器、安全桌面与兼容回退**：Viewer 根据本机显示器 DPI 与受控显示器 `DpiX`/`DpiY` 比例自动缩放光标尺寸与热点（单色/掩码采用最近邻保真，ARGB 采用预乘双线性插值防黑边）。在多显示器光标跨屏、显示器切换、UAC 安全桌面、桌面暂停、GDI/WGC 兼容回退、连接旧版对端或光标创建异常时，安全切换受控态或回退为本地默认箭头。

---

## 自动化测试命令

```powershell
$env:DOTNET_CLI_HOME = Join-Path (Get-Location) '.dotnet'
./scripts/build-native.ps1
dotnet build RelaxDesk.sln -c Release --artifacts-path build/artifacts

# 1. 核心协议、Brotli 压缩、边界校验、TLS 协商与旧版兼容契约
dotnet build/artifacts/bin/RelaxDesk.Tests/release/RelaxDesk.Tests.dll

# 2. Windows 原生元数据与 PointerSyncTracker 状态去重/多屏/UAC/回退契约
dotnet build/artifacts/bin/RelaxDesk.Smoke/release/RelaxDesk.Smoke.dll --windows-contracts

# 3. GDI 系统光标像素一致性、全透明零黑框、DPI 缩放及视口边界契约
dotnet build/artifacts/bin/RelaxDesk.Viewer/release/RelaxDesk.Viewer.dll --pointer-contracts

# 4. 真实 Host <-> Viewer 回环 TLS 端到端动态光标同步（CPU/GPU/静止画面/DPI/旧版兼容）
dotnet build/artifacts/bin/RelaxDesk.Viewer/release/RelaxDesk.Viewer.dll --pointer-sync-contracts build/artifacts/bin/RelaxDesk.Host/release/RelaxDesk.Host.dll
```

---

## 未测试的 Windows 双机场景

HDR 测试时保留 Host 的 HDR 设置。在 `host.log` 中确认 `capture_color` 显示 `hdr_active=true` 和 `capture_api=Windows.Graphics.Capture`。将 Viewer 的鼠标移到远端链接和可编辑文本框。按同一个 `session_id` 核对 Host 的 `source=wgc-win32 mode=Shape` 和 Viewer 的 `effective_mode=Shape`，并目视确认两处分别显示手形和 I 形、画面内没有双光标。WGC 视频保持无光标叠加，Host 使用 Win32 读取当前光标，静止画面时仍可发送样式变化。

自动化契约无法替代真实物理显卡驱动、DWM 硬件光标合成及真实 UAC 安全桌面，请在两台 Windows 10/11 设备上按以下步骤逐项验收：

1. **零延迟移动与无双鼠标**
   - 分别在勾选与取消勾选 GPU 渲染（兼容位图模式）两种方式下连接受控端。
   - 快速画圈移动鼠标，确认本地光标即时响应、无等待远端回包延迟、无远端历史坐标导致的回跳，且远程画面内不出现第二个滞后的残影鼠标。
2. **标准与自定义光标样式及热点精度**
   - 桌面空白处：显示标准箭头，测试点击小图标左上角像素尖端是否精准。
   - 浏览器超链接/按钮：切换为手型光标，食指热点与点击位置一致。
   - 记事本 / VS Code / 浏览器输入框（深色、浅色及 ClearType 彩色文字边缘）：切换为 I 型文本光标，检查无黑框、无乱码，字符间隙点击插入位置准确。
   - 窗口上下、左右及四角边缘（1–2px 命中区）：切换为双向/斜向尺寸调整光标并可正常拖拽缩放。
   - 移动手柄、禁止拖放目标及画图/网页 CSS 自定义光标：确认半透明阴影边缘自然、无黑色毛边或反色块。
3. **静止画面、低帧率与隐藏状态**
   - 将视频设置调至最低帧率（如 5–15 FPS）并保持受控桌面画面静止，在文本编辑器、链接与窗口边框之间移动鼠标，确认光标样式依然即时切换。
   - 在受控端全屏播放会自动隐藏鼠标的视频，确认鼠标停留在远程画面内时同步隐藏；移入顶部蓝色会话工具栏、菜单或移出 Viewer 窗口时立即恢复本机默认箭头。
4. **混合 DPI 与多显示器**
   - 受控端与控制端设置不同缩放比例（例如 100% 对 150%/200%），检查光标大小与控制端桌面比例协调、热点无偏移。
   - 将 Viewer 窗口在控制端不同 DPI 的本地显示器之间拖动，并在顶部工具栏切换受控端的不同显示器，检查光标自动更新且在跨屏时不误隐藏。
5. **UAC、锁屏、桌面切换与断线重连**
   - 在受控端触发 UAC 弹窗（含未开启服务自动暂停恢复与开启系统服务安全桌面两种模式），确认进入和退出 UAC 时无双鼠标、无卡死在旧光标（如 I 型或隐藏态）。
   - 验证短暂断网自动重连、受控端锁屏断开及主动断开连接后，Viewer 光标恢复为默认箭头且无资源泄漏。
6. **可选：真实主机光标样本采集探针**
   - 在已保存凭据与服务器指纹的控制端可执行：
     ```powershell
     RelaxDesk.Viewer.exe --remote-pointer-probe '<host-ip>' '<port>' '<username>' '<fresh-output-dir>' gpu
     ```
   - 在 60 秒采样期间，把鼠标移到远端链接、文本框和窗口边缘并各停留片刻。`result.json` 的 `observations` 每 50 毫秒检查一次远程画面内的 Win32 系统光标，最多记录 256 次状态变化。
   - `ExpectedMode=Shape` 且 `Displayed=remote_shape` 表示 Win32 正在使用 Viewer 创建的远程光标句柄。可用 `BitmapSha256` 在 `shapes` 中找到对应的 `pointer-*.bin`，检查收到的像素。`ExpectedMode=Shape` 且 `Displayed=system_arrow` 表示此时实际显示的是系统箭头。`other_cursor` 表示其他句柄。
   - 探针只保存去重后的光标二进制样本和状态摘要，无桌面画面、指针坐标或凭据。
