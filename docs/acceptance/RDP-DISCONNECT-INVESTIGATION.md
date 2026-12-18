# MSTSC 断开故障与验收

实测基线为 `v0.4.2-roles.20261129-131411.g5e71838`。云端 Windows Server 由 Administrator 通过 MSTSC 开启共享，关掉 MSTSC 后 Viewer 无法连接。重新登录时 Host UI 仍可操作，显示已停止共享、系统服务运行但未连接，以及过期的 IPv4 48200 监听文案。

> 后续工作：控制台附加之外的独立会话路径（由 RelaxDesk 管理本机 RDP 连接）在 [多用户独立会话：RDP Loopback 技术验证](../design/INDEPENDENT-SESSIONS.md) 中给出机制、探针和判据。本文记录的是控制台附加路径的实测与故障证据，不随该方案改变。

## 源码定位

| 检查 | 基线行为 |
| --- | --- |
| 网络 Host 与退出码 | HostShell 的服务协调监视器每 250 ms 校验当前会话。当会话进入 `WTSDisconnected` 时，`EnsureBrokerLeaseAllowedFrom` 抛出 `session-not-active`。租约被 Broker 撤销或连接结束也进入同一处理分支。该分支调用 `StopSharing`，发送 `STOP`，最终取消 Host 全局令牌并关闭监听。正常退出的退出码 0 原先不写入诊断。 |
| Windows 会话及 Worker | SCM 的远程断开通知（4）使 Broker 撤销该会话的协调及输入租约。Broker 自身可继续运行。HostShell 仍在同一已断开的登录会话中，其窗口可以在 MSTSC 重连后继续使用。 |
| 采集及显示 | 活跃媒体会话另有桌面监视器。DXGI Access Lost 和设备丢失已有有界恢复。WGC/HDR、DXGI 及 GDI 出错可能结束媒体会话。生产 TCP/TLS 监听在 `HostAdmission.Run`，普通媒体或采集错误由对应连接任务处理。进程级原生崩溃属于另一条路径。现场缺少断开前后的输出拓扑和 HRESULT，尚无法判定实际变化或哪个事件先发生。 |
| UI | 子进程完成后，旧版切换标题到“已停止共享”，详情只在 DLL 初始化错误时刷新。此前的监听文案可残留，无法据此判断端口仍绑定。 |
| 重连 | `StopSharing` 会取消恢复预算并清空起始桌面。收到的完成事件是 `stopped`，也不会进入异常退出恢复。MSTSC 恢复本身不会重发开始共享命令。 |

这条服务协调路径能解释现场的状态组合。实际先由 WTS 轮询还是 Broker 撤销触发，以及是否同时发生原生故障，需要用同一次复现的日志确认。Windows 也明确允许 DXGI 在会话已断开时返回 `DXGI_ERROR_SESSION_DISCONNECTED`。见 [WTS 会话状态](https://learn.microsoft.com/en-us/windows/win32/api/wtsapi32/ne-wtsapi32-wts_connectstate_class) 和 [DuplicateOutput](https://learn.microsoft.com/en-us/windows/win32/api/dxgi1_2/nf-dxgi1_2-idxgioutput1-duplicateoutput)。

## 第一阶段变更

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

WPF 契约使用回环 TCP/TLS、本机测试 Broker、模拟 Windows 会话状态和合成画面。它们检查协调中断、停止、崩溃和原会话恢复时的 Host 代次、Viewer 授权及监听状态。实际 SCM、DXGI/WGC/GDI、UAC、服务器防火墙和公网路径仍需实测。本阶段没有部署云端版本或采集实际性能数据。

本次验证记录为 .NET SDK 11.0.100 Release 构建零警告、零错误，核心套件报告 14,482 项集成检查通过，26 项 WPF 服务契约及 WPF 异常退出恢复契约通过。运行环境缺少原生图形 DLL，服务契约使用合成 Deflate 画面。

## 后续阶段

### 云服务器实测后的会话恢复条件

2026-11-29 在云服务器复测 `g02a288c`。13:14:31 原网络 Host 开始监听 `0.0.0.0:48200`，13:14:37–38 会话 2 断开并锁定。13:15:40 Viewer 通过 TLS 和身份校验后到达桌面准入，Host 记录 `wts_state=4 locked=True desktop_open_error=5 reason=session-not-active`。13:15:51–52 MSTSC 回到会话 2，协调租约恢复且原 Host PID 仍绑定端口。重连后未观察到新的 Viewer 控制会话。

局域网 Windows 机器复测 `gc41256c` 时，MSTSC 关闭后 Host PID 1172 继续监听 48200。Host 记录显示拓扑不可用和原会话不活动，HostShell 随后以普通断开命令取消控制会话。同时 Broker 的锁屏授权关闭，Administrator 的 RDP 会话处于断开状态，活动控制台属于另一账户。修复后 HostShell 将同一会话的 Windows 断开原因传给 Host，回环 TLS 测试确认 Viewer 可以区分该通知与通用断开。真实恢复仍需原会话获得控制台并通过锁屏授权。

在同一机器复测 `g1b51a26` 时，17:08:47（服务器当地时间）Host 正确记录 `shell_windows_session_disconnected`。随后五次重连均记录 `locked_console_device_verified`，紧接着 Broker 在恢复会话 4 时抛出 SecurityException。SSH 检查时会话 4 属于已断开的 Administrator，活动控制台由另一账户持有，Host PID 24584 仍在监听。该证据定位到 Broker 会话恢复阶段，早于锁屏采集。

解锁功能需要先验证两项独立条件。原授权账户必须有可用的交互会话和显示输出，且 Windows 必须公开该会话的真实登录或锁屏桌面。当前 Broker 只为活动会话签发 Worker 租约，现有安全桌面 Worker 只接受符合条件的 UAC 提示。把断开的会话标为活动或把所有 Winlogon 桌面视为 UAC，会破坏这些授权边界。

下一项实机检查应在云平台提供的控制台或本地 Server VM 上进行。保持原 Windows 账户，记录物理控制台会话 ID、用户会话 ID 和输出枚举，分别检查 RDP 断开后原会话是否可由 Windows 附加、锁定的控制台是否仍有可采集输出。本文复测中的控制台会话为 1，Administrator 的 RDP 会话为 2。若平台只能提供断开的 RDP 会话，应单独验证一个有显示输出的控制台方案。Windows 的 [WTSConnectSessionW](https://learn.microsoft.com/en-us/windows/win32/api/wtsapi32/nf-wtsapi32-wtsconnectsessionw) 需要现有目标会话和权限。DXGI [允许拒绝断开的会话](https://learn.microsoft.com/en-us/windows/win32/api/dxgi1_2/nf-dxgi1_2-idxgioutput1-duplicateoutput)。

如果平台验证通过，锁屏 Worker 应由明确启用的机器级授权启动，限定为原账户、原会话及已受信任且通过 RelaxDesk 认证的 Viewer。Windows 自身处理解锁凭据。解锁切换回普通桌面时应退出锁屏 Worker、释放旧输入并建立新的显示代次及输入授权。授权和画面测试必须覆盖无输出、锁屏状态不明、原会话注销及其他账户占用控制台的情形。

1. **机器级无人值守。** 需要机器管理员显式配置无人值守授权、存放机器证书与设备信任，并让服务监督独立的受限网络进程。手动共享和便携 Host 继续依赖当前交互用户。验收门槛是注销与冷启动之后，原端口仍接受 TLS，原身份与信任仍有效，且网络进程始终使用受限令牌。
2. **Windows 会话及安全桌面。** 需要用 WTS 事件关联机器授权、目标会话和显示代次，分别验证锁屏、Winlogon 与 UAC。切换前释放旧输入、终止旧 Worker，使用 Windows 原生登录校验并要求新的输入绑定。当前 Worker 的授权覆盖普通桌面和特定 UAC 条件。登录前、锁屏解锁和注销后 Worker 尚待实现并进行真实设备验证。
3. **显示与 Headless。** 保留已有 DXGI/WGC/GDI 和显示切换机制。下一步在真实无显示输出和 RDP 输出重新枚举条件下验证捕获及输入暂停，测量恢复时间，再决定是否评估独立可选的 IddCx 驱动及其签名与部署。
4. **实机验收。** 使用 Windows 11 Home 实体机、Windows Server 本地设备或虚拟机、无实体显示器的云 Windows Server。分别覆盖锁屏、注销、冷启动、UAC、MSTSC 生命周期、显示变化、会话隔离、服务升级恢复与卸载。记录各路径的可达性、恢复时间和端到端延迟。

## 2026-11-29 源码修复（`b419960` 之后）

在 `a3e2890` 拆分附加配置、`4298779` 要求 Broker 审批、`f94911d` 放行协议动作之后，对照当前源码发现首个实际失败点：HostShell 读取的 `%ProgramData%\RelaxDesk\rdp\attach-policy.json` 没有写入者，而 UI 授权写入的是 `%ProgramFiles%\RelaxDesk\Broker\broker-install.json` 的 `LockedConsoleEnabled`/`Owner`。结果附加不会启动，Viewer 只能看到桌面不可用。

同一轮修复的时序问题：

- 附加可能先于 HostShell 的租约清理完成；旧清理看到会话已 `Active` 会走普通 `DISCONNECT`，丢失 `WindowsSessionDisconnected`。现在按失败原因、当前桌面和 `SessionRdpAttach.IsAttached` 判断 Windows 会话转换。
- 自动重连携带 `reconnectOnly=true`；旧会话释放期间 Host 返回 `admission-pending-v5`/`admission-busy-v5`，旧 Viewer 只把 `admission-desktop-unavailable-v5` 当可重试。现在 `admission-pending-v5` 始终在 5 次/120 秒窗口内重试，`admission-busy-v5` 仅在 Viewer 已进入桌面恢复后重试。
- `StopSharing` 和撤销机器授权现在释放 loopback helper；停止后抑制再附加。
- 新增 `--rdp-attach-contracts`：真实 Host 进程、TLS/媒体和跨进程测试 Broker，合成 WTS/RDP 客户端；覆盖 Viewer 已连接时断开、附加先于租约重建、新 Viewer、停止抑制和撤销释放。

本轮契约通过，但**没有新的 Server 2022 实机证据**。实机复现步骤、证据字段、预期日志和缺失证据见[无人值守 MSTSC 断开验收](UNATTENDED-RDP-ACCEPTANCE.md)。
