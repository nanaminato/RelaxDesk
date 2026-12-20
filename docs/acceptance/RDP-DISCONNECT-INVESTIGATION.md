# MSTSC 断开后无法恢复桌面

关闭 MSTSC 窗口后，原用户可能仍登录，但会话已断开。先区分监听、授权和桌面可用性。端口仍在监听只能说明 Host 可达。

| 状态 | 来源和转换 |
| --- | --- |
| 用户共享意愿 | HostShell 的开始和停止操作。Broker 租约结束不会清除意愿。 |
| 网络监听 | Host 报告已绑定的端点和端口。子进程结束时清除端点以及 UI 的旧监听详情。 |
| 系统服务 | SCM 运行状态与 HostShell 的协调租约独立。租约丢失时当前 Viewer 授权结束，Host 保留监听。 |
| Windows 会话 | SCM 记录 WTS 事件类型及会话 ID。HostShell 恢复时验证原会话及控制台关系。 |
| 桌面及显示 | 通过密码和设备证明后，Host 检查 Windows 会话、桌面和选定显示。不可用时返回 `admission-desktop-unavailable-v5`，更新版 Windows Viewer 可显示原因。旧 Viewer 可能显示通用认证或协商错误。 |
| 媒体采集 | 活跃 Viewer 的采集与编码日志记录阶段、HRESULT、完成帧数及重建结果。媒体会话结束后可在桌面可用时重新连接。 |
| 输入授权 | 协调租约、每个 Viewer 的授权、受保护 Worker 的输入租约分开。失去协调租约时拒绝新批准，现有 Worker 继续按原有会话与桌面约束撤销权限。 |

协调连接每两秒检查是否可以恢复。获得新租约后可由 Viewer 重新连接，原网络 Host 和证书保持不变。新的连接继续经过原有认证与设备信任检查。原会话离开时，修复允许网络可达并反馈桌面不可用。已经中断的媒体会话仍需重新连接。

## 目标环境复现

1. 从 MSTSC 登录同一 Administrator，启用并连接系统服务，监听 IPv4 通配地址。记录 Host PID、端口、Viewer 版本和 TLS 指纹。验证至少一个受信任 Viewer 能收到帧和输入。
2. 分别在 Viewer 已连接和无 Viewer 时关闭 MSTSC。用另一台机器测试 `Test-NetConnection <Host> -Port 48200`，随后用受信任 Viewer 验证 TLS 及桌面不可用反馈。对照 `listener_started`、`listener_closed`、`host_cancel` 和 Broker 事件确认端口所有者及取消来源。
3. 用 MSTSC 返回原会话，核对协调租约恢复、Host PID 与端口未变、TLS 指纹一致。用 Viewer 重新连接，检查新画面、分辨率及键鼠。按住一个修饰键断开 MSTSC，恢复后检查没有残留按键状态。
4. 复现时记录 `query session`、`Get-NetTCPConnection -LocalPort 48200 -State Listen` 及在对应会话中运行 `RelaxDesk.Host.exe --list-displays` 的结果。按时间合并 `%LOCALAPPDATA%\RelaxDesk\logs\host-shell.log`、同目录 `host.log` 和 Application 日志中 RelaxDesk 服务事件。记录断开前、断开期间和恢复后的时刻，保留日志轮转文件。
5. 点击停止共享，核对监听消失且 UI 报告已关闭。再次测试锁屏、解锁、UAC、显示移除、Broker 异常退出和 Windows 用户会话切换。

## 自动化验证入口

```powershell
dotnet build RelaxDesk.sln -c Release
dotnet run --project src/RelaxDesk.Tests -c Release --no-build
$hostPath = 'src/RelaxDesk.Host/bin/Release/net11.0-windows/RelaxDesk.Host.dll'
$brokerPath = 'src/RelaxDesk.Service/bin/Release/net11.0-windows/RelaxDesk.Service.dll'
$shellPath = 'src/RelaxDesk.HostShell/bin/Release/net11.0-windows/RelaxDesk.HostShell.dll'
dotnet $shellPath --service-contracts $hostPath $brokerPath
dotnet $shellPath --recovery-contracts $hostPath
```

WPF 契约使用回环 TCP/TLS、本机测试 Broker、模拟 Windows 会话状态和合成画面。它们检查协调中断、停止、崩溃和原会话恢复时的 Host 代次、Viewer 授权及监听状态。

## 未测试

MSTSC 断开后，使用实际 SCM 服务、DXGI/WGC/GDI 和 UAC 的恢复流程，以及服务器防火墙和公网路径下的重连。

真实桌面和自动附加按[无人值守验收](UNATTENDED-RDP-ACCEPTANCE.md)复测。
