# Host 视频策略交付验证

2026-12-06 从 `e5fbfff` 生成 Windows x64 Host 和 Viewer 角色 ZIP，并使用仓库固定的 RelaxPack `bb8bdcc7` 构建两份标准安装 EXE。Host 应用为框架依赖部署，服务和提权输入组件为自包含部署。Viewer 为框架依赖部署。

| 检查 | 结果 |
| --- | --- |
| 角色 ZIP 和安装载荷 | 校验了 SHA-256、源提交、原生 ABI 4 和载荷收据。两份角色包均无 `host-video-policy.json` |
| 无策略文件的默认值 | 包内 Host UI 使用独立空目录验证。额外帧率、码率、分辨率上限为空，软编强制关闭，允许 4:4:4 和 RGB 无损 |
| Host UI 保存 | 保存、重新打开、无效值保留上次设置、清除及原子替换通过 |
| 三项数值上限 | Host 合成会话的初始帧和连接中变更均夹取到 15 FPS、2 Mbit/s、720p，Viewer 显示限制原因 |
| 强制软件 | 实际画面使用 Microsoft software H264 MFT，Viewer 显示是 Host 策略所致 |
| 禁用 4:4:4 | 包内 FFmpeg 已就绪，4:4:4 请求回退到 H.264 4:2:0，Viewer 显示 Host 禁用原因 |
| 禁用 RGB | Host 在发送媒体前拒绝显式 RGB 无损请求，Viewer 显示 Host 策略状态 |

从解压产物运行 WPF 和回环 TLS 测试。源码构建的 4:4:4 回退测试需要设置 `RELAXDESK_FFMPEG_444` 或将 FFmpeg 放在 Viewer 的 `ffmpeg` 子目录。安装器通过编译、载荷检查和最终哈希校验。干净 Windows 账户的安装、升级和物理远程桌面仍待单独复测。

本机产物保存在 `build/mstsc-policy-gated-roles` 和 `build/mstsc-policy-gated-installers`。
