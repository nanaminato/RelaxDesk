# 故障排查与日志

## 连接失败

![先确认 Host 已开始共享，再检查地址和路由、身份和授权，最后按错误阶段查日志。](../images/connection-troubleshooting.svg)

| 现象 | 下一步 |
| --- | --- |
| 连接超时 | 检查 Host 是否正在共享。核对 Viewer 填写的实际地址和端口，再按[异地访问指南](REMOTE-ACCESS.zh-CN.md)检查路由或端口映射 |
| 证书指纹不一致 | 取消连接。通过可信渠道重新核对 Host 身份和完整指纹 |
| 登录失败或等待批准 | 使用 Host 中设置的用户名和密码，检查 Host 弹窗或验证器提示。设备被占用时按[接管流程](SESSION-ADMISSION.md)操作 |
| 仍无法连接 | 查看两端版本和最近一次错误详情，按错误阶段与关联标识[收集诊断](#收集诊断) |

## 黑屏、输入与声音

- 黑屏或画面冻结：确认 Host 处于登录、解锁的普通桌面，检查两端版本、驱动与所用视频路径；降低画质后重试并记录实际结果。
- 输入异常：先核对焦点、缩放、显示器切换及目标窗口权限，见[输入说明](INPUT.md)。
- 没有声音：检查本地资源中的声音选项、Host 是否播放、两端默认音频设备以及会话静音和音量。
- 文件粘贴失败：重新复制并等待准备完成，确认目标账户有权限和空间；断线后不要假设原队列仍有效。
- 安装或服务维护失败：关闭相关应用后查看详情，保留收据和未知文件，见[安装](EXE-INSTALLERS.md)及[服务](SERVICE-SETUP-UI.md)说明。

## 分享连接统计

Windows Viewer 的连接统计窗口提供「复制脱敏报告」。该报告保留分辨率、传输方式及性能指标，省略服务器地址、登录方式、活动 ID、本机系统说明和时间。原「复制详情」及 Ctrl+C 仍复制完整报告；公开分享前先预览剪贴板内容。

## 收集诊断

诊断日志默认关闭。开关保存在本机，切换后应用于后续日志，无需重启。关闭前已排队的记录仍可能写入。

- HostShell：打开「设置 → 诊断与日志」，勾选「启用诊断日志」。该开关同时控制同一 Windows 用户下的 Host 日志。
- Windows Viewer：打开连接页面的「选项 → 高级」，勾选「启用诊断日志」。
- Android：打开主页面的「更多 → 诊断」，选择「开启诊断日志」或「关闭诊断日志」。通过 `adb logcat -s RelaxDesk RelaxDeskPerf RelaxDeskPipeline RelaxDeskCodec RelaxDeskAudio` 采集。

日志位于 `%LOCALAPPDATA%\RelaxDesk\logs`，文件名为 `host.log`、`host-shell.log` 和 `viewer.log`，轮转档为 `.1` 至 `.3`。关闭后已有文件仍可用于排查。日志队列有界，压力下可能丢记录。RDP 辅助程序日志和 Windows 事件日志有各自的收集入口。

Viewer 可展开安全错误详情，复制阶段、类型、HRESULT 和本地关联 ID。两端关联 ID 不保证相同，请同时提供时间和步骤。Android 源码测试可用 ADB logcat 收集 `RelaxDeskPerf` / `RelaxDeskPipeline`，记录设备、构建配置和采样窗口。

### 对比 Host 和 Windows Viewer 的鼠标样式

两端开启日志后，复现箭头、文本光标、缩放光标等切换。在 `host.log` 和 `viewer.log` 中按相同的 `session_id` 搜索 `cursor_stage=`。每次重新连接会生成新的诊断会话 ID。

- Host 的 `capture` 和 `send` 分别记录采集后的有效光标状态和控制通道写入成功的状态。`queue_dropped` 是发送队列累计丢弃数。
- Viewer 的 `receive`、`apply`、`fallback` 和 `ignore` 分别记录收到、应用、回退和忽略的状态。`visibility` 表示远程光标显示区域是否激活。
- 对照 `display_generation`、`mode`、`shape_id`、尺寸和热点。形状 ID 是传输字节的摘要，日志只记录摘要和字节数。旧版视频内嵌光标只记录协商路径。

### 排查多行 PowerShell 粘贴

在一端复制命令后，先在另一端粘贴到记事本，确认管道符、引号和换行完整。再在两端分别粘贴到 PowerShell，确认命令进入输入区，并按 Enter 执行。如果只在一端失败，记录 PowerShell 版本、终端名称、粘贴方式和完整报错。

`$env:LOCALAPPDATA` 取执行命令的机器和用户的路径。两端日志文件与命中行可能不同。用 `Test-Path "$env:LOCALAPPDATA\RelaxDesk\logs"` 确认当前用户的日志目录是否存在。

报错请包含：两端版本、OS、CPU/GPU/驱动、分辨率/DPI/HDR、网络与传输模式、复现步骤及脱敏错误详情。性能问题附实际统计窗口，区别目标 FPS 与收到/提交 FPS。

发送前检查隐私，不上传密码、私钥、设备凭证、会话票据、业务截图、完整输入或剪贴板内容。不要把未经检查的抓包载荷作为普通问题附件。
