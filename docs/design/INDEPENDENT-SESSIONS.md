# 多用户独立会话：RDP Loopback 技术验证

## 2026-11-29 Windows Server 2022 直接接回验证

隔离验证在 Windows Server 2022 build 20348 上执行。旧 HostShell 和本机 mstsc 辅助进程退出后，另一台机器的 mstsc 持有 Administrator 会话 4，codexdev 保持在控制台会话 3。探针使用构建产物临时运行，未调用 `WTSDisconnectSession`。

| 观测 | 结果 |
| --- | --- |
| 外部 mstsc 与 Administrator 会话 | Windows 替换连接。探针启动后约 1,076 ms 观察到会话 4 断开，约 1,848 ms 观察到原会话 4 恢复 Active。原外部 TCP 端点结束。 |
| 回环归属 | 探针连续至少 2 秒确认会话 4 的 SID 不变，且 RDP 服务端的连接源端口对应探针自己的中继。第一次未隔离的试验被旧 HostShell 的中继干扰，未通过此判据。 |
| codexdev | 控制台一直是会话 3。前后快照中 SID、Active 状态和归属一致，其他会话也通过不变量检查。 |
| 清理 | 探针销毁自己的回环客户端，Administrator 会话 4 随后为 Disconnected。临时计划任务和程序已删除。 |
| 被动接回对照 | 已断开的会话使用现有 mstsc 命令行约 1,281 ms 恢复 Active，控制台与会话 ID 不变。尝试用关闭自动重连的 `.rdp` 文件启动时，22 秒内没有连接到中继。产品保留原启动方式，通过关闭中继监听阻止下一次接入。 |

使用有管理员权限的 PowerShell 复测。先停止目标会话中的旧共享并退出 HostShell，再从另一台机器接回目标账户并保持 mstsc 打开。显式填写现场确认的原会话 ID、控制台 ID 和目标账户 SID。成功切换会替换当前的 mstsc 连接。

```powershell
.\scripts\rdp-session-acceptance.ps1 -Mode direct -SessionId 4 -ConsoleSessionId 3 -OwnerSid <Administrator-SID> -ServiceExe <本次构建的服务程序> -HostExe <本次构建的Host程序> -Timeout 25
```

被动恢复先清理失效的协调租约，再启动附加并建立新租约。主动接管由受信 Viewer 手动确认，Broker 验证设备签名与机器无人值守授权，将一次性授权绑定到原 Windows 会话及登录身份。只有持有该会话协调租约的 HostShell 可以消费授权。Broker 和 HostShell 按同一个 18 秒截止时间处理过渡，预期的 RDP 断开或锁屏只保留协调租约。输入租约仍按原规则撤销。

HostShell 让 Windows 自行完成切换。确认本轮回环连接接回后，中继停止接受新连接并保留现有连接。超时、撤销或失去归属时释放本轮连接并暂停被动附加。Viewer 收到外部接管终止原因或对应准入拒绝时结束恢复，自动重连没有主动接管权限。

归属检查使用当前活动 RDP 会话、服务端 TCP 端点和本轮中继源端口。存在多个活动 RDP 会话或多个已建立的监听端口连接时，归属暂按未知处理。确认外部客户端接回才写入让出标记并使用 120 秒冷却。helper 或中继自行失效时，记录独立原因，等待短暂冷却后走被动恢复。

### 产品双向切换验收

部署版本为 `0.4.2-roles.20261129-213203.g84d7d93`。Host 和 Viewer 使用同一源码修订的角色包，Broker 由 Host 包更新到 `app-45c6554f91fd4bb3a19ad7ae499dd597`，保留已配置的 Administrator 无人值守授权。Host 运行于 Administrator 会话 4，Windows Viewer 运行于工作站。外部 RDP 客户端使用手机，原物理控制台由 codexdev 保持。

| 验收项 | 观察 |
| --- | --- |
| Viewer 显式接管活动 RDP | 两轮成功。Broker 每轮记录一次签发和消费，耗时约 4.27 秒和 3.47 秒（签发到 Broker 确认就绪）。Windows 事件记录外部 RDP 断开并由回环接回会话 4。Viewer 显示桌面，普通输入得到操作员确认，并有 Worker 的输入转发记录。 |
| 外部 RDP 夺回会话 | 两轮均接回会话 4。第一轮 Host 明确发送 `ExternalRdpTookOver`，Viewer 退出连接。观察窗口内未出现 Viewer 自动接管请求。 |
| 接管中途失败 | Windows 已接到回环、Broker 尚未确认就绪时，定向结束本轮在会话 4 创建的 mstsc 子进程。约 0.54 秒后 Broker 报告 `ready=False`，Viewer 显示失败。手机输入密码后第一次重连即接回会话 4。Broker 报失败到观察到回接约 15 秒，其中包含人工输入密码和操作的时间，未单独测量认证或重连耗时。期间未有第二次接管。 |
| 控制台隔离 | 正向、反向和故障测试的连续采样均未发现会话 3 变化。事件日志中的 RDP 接入与断开均属于会话 4。 |

Release 构建零警告、零错误。自动测试通过 54 项准入检查和 17 项跨进程附加协调检查，以及默认核心测试集。以上实测时间衡量会话过渡，未测量 Viewer 渲染延迟或 Windows Home 性能。

归属判定回归使用 `6f95d17` 同源 Host、Broker 和 Viewer。手机 mstsc 接回会话 4 后，Host 发出 `ExternalRdpTookOver`，HostShell 记录让出。再次接管并结束回环 helper 后，HostShell 记录 `session_attach_helper_failed`，没有留下让出标记，约 20.6 秒后新的 helper 就绪并重建租约。该轮仅确认 Host 侧恢复，未观察到原 Viewer 自动重建连接。控制台会话 3 的采样没有变化。

异常退出试验发现旧 helper 的 mstsc 子进程仍存活，随后清理了该进程。`49f3478` 在恢复 mstsc 线程前，把它加入带关闭清理语义的 Windows Job Object。用相同 Server 和 Administrator 会话启动临时 helper 并指向独立的本机测试端口，结束 helper 后约 360 ms 确认它的 mstsc 子进程退出。测试前后，现有 RDP TCP 连接和会话 3、4 的 WTS 快照一致。

更新：2026-11-29。状态：**Phase 1（技术验证）实现完成；HostShell loopback 附加 pilot 已接入，本轮修复授权来源、断开→附加→租约重建时序和停止/撤销释放。目标 Windows Server 2022 的实机复测仍待执行。** 本文记录机制定位、Windows 事实、验证工具、判据与剩余风险，以及 Phase 2 的架构边界。模拟与单元测试不能代替本文列出的实机结论。本文混有不同提交的记录：第 9 节的 192.168.1.3 观测来自早前提交，不等于 `b419960` 之后的复测；本轮结果见[无人值守 MSTSC 断开验收](../acceptance/UNATTENDED-RDP-ACCEPTANCE.md)。

## 1. 要解决的问题

现场：Windows Server 上 `codexdev` 占用活动控制台并正常工作；Administrator 通过 MSTSC 登录、安装并运行 RelaxDesk Host，关闭 MSTSC 但不注销；Viewer 连接时设备证明成功，Broker 恢复原会话被拒绝。

根因不是错误分类，而是**会话附加路径本身依赖活动控制台**：

| 位置 | 依赖 |
| --- | --- |
| `src/RelaxDesk.Session/Broker/LockedConsoleRecovery.cs` | 恢复只调用 `WTSConnectSessionW`，把原会话附加到**活动控制台**。控制台属于其他账户时按设计拒绝（`LockedConsoleOccupiedException`）。 |
| `src/RelaxDesk.Windows/Session/WindowsSessionAccess.cs` | `session-not-active` 判定把 `WTSDisconnected` 排除在可用桌面之外。 |
| `src/RelaxDesk.Host/Session/HostAdmission.cs` | 桌面准入失败即返回 `admission-desktop-unavailable-v5`，媒体会话不会建立。 |

MSTSC 关闭后，Administrator 的会话是 `WTSDisconnected`：进程与应用都还在，但会话没有显示终端。Windows 只在会话**已连接**时才向该会话提供可用于采集的显示输出。因此要恢复原桌面，必须让这个会话重新获得一个显示连接，而不是借用别人的控制台。

## 2. Windows 事实与设计约束

| 事实 | 依据 | 对方案的影响 |
| --- | --- | --- |
| 断开（`WTSDisconnected`）的 RDP 会话保留进程与应用状态，重新以同一账户连接时 Windows 会接回原会话。 | [MS-RDPBCGR 自动重连](https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-rdpbcgr/e729948a-3f4e-4568-9aef-d355e30b5389)、[WTS 会话状态](https://learn.microsoft.com/en-us/windows/win32/api/wtsapi32/ne-wtsapi32-wts_connectstate_class) | 只需建立一个到本机的 RDP 连接，不必注销、切换或结束会话。 |
| 同一账户存在多个会话时"接回原桌面"不唯一。 | 同上 | 规划器显式拒绝同账户第二会话（`rdp-attachment-duplicate-session`）。 |
| 当前 Windows 11 23H2+ / Server 2025 的 RDP 客户端会在握手前拒绝"目标为 loopback 且端口 3389"的连接，并报告"已有控制台会话"。Server 2022 通常不触发。 | [客户端 loopback:3389 限制与 3390 规避](https://ittrip.xyz/win-server/rdp-loopback-3389-w11-svr2025)（社区实测，非微软官方文档） | RelaxDesk 不修改系统端口与策略，而是在 `127.0.0.1:<临时端口>` 起一个仅回环的 TCP 中继，转发到本机 RDP 监听端口。该判断必须在目标机器上由探针确认。 |
| `WTSConnectSessionW` 只能把会话连接到本机现有会话（控制台），且要求会话权限与已登录目标。 | [WTSConnectSessionW](https://learn.microsoft.com/en-us/windows/win32/api/wtsapi32/nf-wtsapi32-wtsconnectsessionw) | 不改写它，也不放宽控制台占用检查；独立会话走 RDP 连接，不碰控制台。 |
| 未安装 RDS 角色的 Windows Server 允许 2 个并发远程管理连接，无需 RDS CAL；超出需 RDS 角色与 CAL。 | [Windows Server RDP 限制](https://learn.microsoft.com/en-ie/answers/questions/5946518/how-many-active-users-can-log-in-to-a-windows-serv) | 本方案只新增 **1 个** RDP 连接（Administrator 会话）；`codexdev` 仍走控制台。若目标机器已部署 RDS 角色，CAL 由机器既有授权决定，RelaxDesk 不绕过许可。 |
| DXGI Desktop Duplication 在 RDP/锁定会话中并不可靠，WGC 与 GDI 是既有回退。 | 既有实现与社区报告（[Captura 说明](https://errors.standardbeagle.com/MathewSachin/Captura/desktop-duplication-is-not-supported-on-this-syste/)） | 采集能力必须在该会话内实测（探针 `--session-capability-report`），不能假设 DXGI 可用。 |
| `WTSQueryUserToken` / 跨会话启动进程需要 LocalSystem 与 `SeTcbPrivilege`。 | 既有 `InteractiveSessionLauncher` 与 `SessionUserProcess` | RDP 客户端必须由 Broker 在目标会话中启动；普通管理员权限不够。 |

## 3. 方案：由 RelaxDesk 管理本机 RDP 连接

```
Viewer ──TLS──> Host（运行在 Administrator 会话 4，捕获/编码/输入）
                        │ 命名管道（设备证明 + 机器策略）
                        ▼
                 Broker（LocalSystem，会话 0）
                        │ 1. 启动回环中继 127.0.0.1:P → 127.0.0.1:RDP
                        │ 2. 在会话 4 启动 RDP 客户端（独立桌面/离屏）
                        │ 3. 观察 WTS：会话 4 变 Active，控制台所有者不变
                        ▼
         会话 4 重新获得 RDP 显示终端；原应用与桌面状态保留
```

关键点：

1. **不碰控制台**：`codexdev` 的会话、显示、输入都不参与。附加的只是 Administrator 自己的 `WTSDisconnected` 会话。
2. **显示来源仍是会话自身**：会话重新连接后，Host 用既有管线在会话内采集。RDP 客户端只提供显示终端，Viewer 看到的画面不经过 mstsc 窗口。
3. **客户端不可见**：`hidden` 模式在会话内新建私有桌面（`CreateDesktopW`）承载 mstsc，`offscreen` 模式把窗口移到屏幕外。两种模式都不进入被采集的 Default 桌面。
4. **回环中继只回环**：`LoopbackTcpRelay` 只监听 `127.0.0.1`、只转发到 `127.0.0.1`、限制并发连接数，不能用作对外端口转发。
5. **凭据不进入 RelaxDesk 文件**：客户端使用当前会话账户的 Windows 登录（SSO）或用户在**自己的**会话中通过 `cmdkey` 写入的 Credential Manager 条目。RelaxDesk 不接收、不保存明文 Windows 密码，也不把 RelaxDesk 设备信任当作 Windows 登录授权。

## 4. 本轮实现（Phase 1）

| 组件 | 文件 | 作用 |
| --- | --- | --- |
| 路由决策与不变量校验 | `src/RelaxDesk.Core/Session/SessionAttachment.cs` | 纯函数规划：仅在"策略启用 + 会话属于授权 SID + 会话不是控制台 + 状态为 Disconnected + 无同账户第二会话 + RDP 监听可用"时允许附加；附加后校验控制台与其他会话未被改动。 |
| 回环中继 | `src/RelaxDesk.Core/Transport/LoopbackTcpRelay.cs` | 仅回环的 TCP 中继，规避客户端 loopback:3389 限制。 |
| `.rdp` 生成 | `src/RelaxDesk.Core/Session/RdpConnectionFile.cs` | 只允许 `127.0.0.1:<中继端口>`，禁用对外地址与凭据提示。 |
| WTS 会话表 | `src/RelaxDesk.Session/Rdp/WindowsSessionTable.cs` | 枚举会话、状态、锁定、协议、控制台 ID、RDP 监听端口与用户 SID。 |
| 跨会话启动 | `src/RelaxDesk.Session/Rdp/SessionUserProcess.cs` | `WTSQueryUserToken` + 用户环境块 + `CreateProcessAsUser`，把辅助进程放进目标会话。 |
| 会话内 RDP 客户端 | `src/RelaxDesk.Host/Verification/RdpSessionClient.cs` | 建私有桌面/离屏窗口、以用户身份启动 mstsc、保持连接、清理临时 `.rdp`。 |
| 会话内能力报告 | `src/RelaxDesk.Host/Verification/SessionCapabilityReport.cs` | 在该会话内记录桌面状态、显示拓扑、DXGI/WGC/GDI 采集、硬件编解码、普通输入令牌；UAC 明确记为未测试。 |
| 探针 | `src/RelaxDesk.Service/Rdp/RdpLoopbackProbe.cs` | 编排 Phase 1 全部步骤并输出 `probe_*` 证据行。 |
| 验收脚本 | `scripts/rdp-session-acceptance.ps1` | 以 LocalSystem 运行探针，保存 transcript，支持保持连接供 Viewer 实测。 |

`--dump-sessions`、`--rdp-loopback-probe` 只在显式调用时执行，不进入 Host/Viewer 正常运行路径，因此 Windows Home 现有性能与功能不变。

## 5. 目标机器上的验证步骤

在 Administrator 的 RDP 会话仍打开的窗口里先布置好测试应用，然后：

```powershell
# 1. 会话快照：记录控制台会话与 Administrator 的会话 ID
.\rdp-session-acceptance.ps1 -Mode sessions

# 2. 关闭 MSTSC（不要注销），确认会话变为 Disconnected

# 3. 只读验证：中继自检、RDP 端口可达、规划决策
.\rdp-session-acceptance.ps1 -Mode dry -SessionId <Administrator 会话 ID>

# 4. 真正附加并保持连接，随后用 RelaxDesk Viewer 连接验证画面/输入/剪贴板/UAC
.\rdp-session-acceptance.ps1 -Mode attach -SessionId <会话 ID> -KeepAlive

# 5. 结束附加
.\rdp-session-acceptance.ps1 -Mode stop
```

探针输出判据：

| 证据 | 通过条件 |
| --- | --- |
| `probe_plan action=AttachRdp` | 策略、SID、会话状态、控制台归属全部符合 |
| `probe_relay_selftest forwarded=True` | 中继在本机实际转发字节 |
| `probe_session_state ... state=Active` | 目标会话真的被 RDP 重新连接，而不是被判为成功 |
| `probe_invariants ok` | 会话 ID 未变、控制台未变、其他会话状态与所有者未变、无新增/重复会话 |
| `probe_attach_success ...` | 上述全部成立 |
| `probe_capabilities denial=null capture=frames=10 ...` | 该会话内桌面可采集、有分辨率与实际帧耗时 |
| `probe_restored state=4` | 结束后会话回到 Disconnected，会话 ID 仍相同 |
| `probe_result failed ...` | 记录 `reason`、`win32`、客户端日志尾部，作为下一轮定位输入 |

注意：

- 客户端尚未通过凭据时，mstsc 可能停在凭据对话框，表现为"会话未变 Active 且客户端仍存活"；探针会在超时后记录 `probe_log` 尾部。SSO 失败时按第 6 节配置 Credential Manager 后重试。
- 第 4 步必须逐项人工确认：**关闭 MSTSC 后仍能连续采集**、输入不串到 `codexdev`、剪贴板只在会话内、UAC 提示出现在该会话。探针无法替代这些观察。

## 6. 凭据与授权

- **优先 SSO**：客户端以目标会话自身账户在会话内启动，使用该交互登录的现有凭据。若目标机器策略允许，不会出现密码输入，也不产生新的凭据存储。
- **回退 Credential Manager**：由该 Windows 用户在**自己的会话**执行一次
  `cmdkey /generic:TERMSRV/127.0.0.1 /user:<账户> /pass`（交互输入），凭据由 Windows 以 DPAPI 保护。RelaxDesk 只引用，不读取、不记录、不复制。
- **RelaxDesk 设备信任 ≠ Windows 登录授权**：Phase 2 的机器策略必须单独记录"允许哪些 SID 的哪些会话可通过本机 RDP 附加"，默认为关闭，并要求显式管理员确认与可撤销。
- **控制台归属从不改变**：规划器与校验器把"控制台会话 ID 变化"和"其他会话状态变化"都视为失败，附加过程中不会调用 `WTSConnectSessionW`、不会结束或注销其他账户。
- **许可**：不修改 RDP 组件、许可检查或系统策略；仅使用机器已有的 RDP 监听与授权。

## 7. 尚未验证的风险

| 风险 | 说明 | 处理 |
| --- | --- | --- |
| 隐藏/离屏客户端是否稳定渲染 | mstsc 在非活动桌面或屏幕外可能停止呈现或回收资源，导致会话又变 Disconnected。 | 探针分别验证 `offscreen` 与 `hidden`，记录可保持 Active 的时长；必要时改为内置无窗口 RDP 后端。 |
| RDP 会话中的采集 | DXGI Duplication 在 RDP 会话可能返回 `DXGI_ERROR_UNSUPPORTED`/`SESSION_DISCONNECTED`；WGC/GDI 回退的实际帧率未知。 | `--session-capability-report` 实测每种路径与耗时；不达标的路径在 Phase 2 降级策略中显式处理。 |
| 锁屏与 UAC | 会话重新连接后若仍锁定，先在会话自己的 Winlogon 桌面解锁；UAC 提示的采集与注入尚未验证。 | 复用现有锁屏 Worker 思路，但必须先确认该会话可被附加、Winlogon 桌面可采集；不在本轮宣称已验证。 |
| 凭据模式 | SSO 可能被 NTLM/凭据委派策略拒绝；Credential Manager 方式需要用户操作。 | 探针记录失败原因，机器策略显式选择模式；不以明文保存密码。 |
| 分辨率与 DPI 变化 | 客户端连接会设置会话显示尺寸，可能让应用重新布局。 | Phase 2 记录原分辨率并按原尺寸连接；探针先记录实际值。 |
| 客户端 loopback:3389 限制的实现差异 | 该限制是客户端行为，版本间可能变化。 | 中继端口与真实端口都记录；若直接 3389 被拒而中继成功，即为证据。 |
| RDS 许可 | 已部署 RDS 角色的机器需要 CAL。 | 文档与检测项说明；不修改许可检查。 |

## 8. Phase 2 架构边界（未开始）

在目标机器通过第 5 节全部判据后：

1. `SessionProvider` 抽象：`ConsoleSessionProvider`（现有轻量路径，保持不变）与 `RdpLoopbackSessionProvider`（本方案）。
2. Broker 按"经机器策略授权的 Windows SID + 目标会话"路由，而不是按活动控制台；管道证明与 RelaxDesk 设备信任继续独立校验。
3. 每个会话独立的客户端进程、中继、输入、剪贴板、采集与清理；会话结束或策略撤销立即释放。
4. 不改变 Windows Home 路径：未配置独立会话策略时不会启动任何新进程或新监听。

在上述验证完成前，不把本方案接入 Host 准入与 Broker 路由；现有控制台占用检查保持原样，避免以未验证机制替换安全边界。

## 9. 自动化状态

### 2026-11-29 实机结果（192.168.1.3，Windows Server 2022）

现场：codexdev 占用控制台会话 3；Administrator 会话 4 由 mstsc 断开并锁定；Host 在会话 4 监听 48200。

| 观察 | 结果 |
| --- | --- |
| 规划与中继 | `probe_plan action=AttachRdp`；中继自检通过；`127.0.0.1:3389` 可连 |
| 会话重新连接 | `Disconnected → Active`，约 1.0 s；会话 ID 仍为 4 |
| 不变量 | 控制台仍为 3；codexdev 会话状态/所有者不变；无重复会话 |
| 采集 | RDP 会话内 DXGI 可用（1280×800；`environment=rdp`）；GDI 30 帧 p50 24.57 ms |
| 硬件编码 | `d3d11_available=true`、`h264_hw_encoder=true` |
| Viewer 端到端 | Host 记录 `input_route=service-system-worker`、`media_transport=UDP`、`admin_input_first_forwarded`、`dxgi_changes frames=378`；控制台会话未变 |
| 断开恢复 | 客户端结束后会话回到 `Disconnected`；控制台与另一会话不变 |

实测踩到并已修复的障碍：

1. `.rdp` 文件会触发“打开 RDP 文件”安全确认，且无法程序化确认；改用 `mstsc /v:127.0.0.1:<中继端口>`。
2. 凭据提示由独立进程显示，窗口枚举不可见；需在该会话用户的 Credential Manager 中预置 `TERMSRV/127.0.0.1` 条目（Windows 以 DPAPI 保护，RelaxDesk 不保存明文）。
3. `cmdkey` 在 WMI/批处理登录会话中不能写凭据；必须由该会话的交互登录执行。
4. 普通用户不能把私有桌面的 owner 设为 SYSTEM；应以当前用户为 owner 再显式授权。
5. 可见桌面承载 mstsc 会产生**自引用镜像**；必须放在私有桌面，且证书提示要由切换到该桌面的线程处理。

早前版本的架构约束：HostShell 的协调租约每 250 ms 检查会话；Host 内附加的约 1.2 秒过渡里会话为 `Disconnected`，HostShell 会按旧逻辑结束当前 Viewer 授权。该约束已由 HostShell 在租约判定前附加（`SessionRdpAttach`，私有桌面、以自身 Host 可执行文件为 helper）解决；本轮再修掉附加授权来源、清理原因和 Viewer 重试窗口。临时 SYSTEM 守护进程（`--rdp-attach-watch`）仍保留为无 HostShell 部署的回退，不随重启自动恢复，`C:\ProgramData\RelaxDesk\rdp\watch.enabled` 为开关。

早前实测（不是本轮 `b419960` 后的复测）：`shell_session_attach_started → ready`（1.2 s）后 Viewer 正常（`input_route`、`capture_display 1280×800`、`admin_input_first_forwarded`），控制台会话未变。

已知时序与遗留项（对照 `a3e2890`、`4298779`、`f94911d` 和当前源码）：

| 遗留项 | 当前状态 |
| --- | --- |
| 关闭 mstsc 后“断开 → 附加 → Broker 租约重建”约 2–4 秒，期间 Viewer 被拒绝 | **已按源码修复**：`ConnectionRecovery` 允许 `admission-pending-v5`，并在 Viewer 已进入桌面恢复时允许 `admission-busy-v5`；`ServiceCoordination` 即使附加先完成也发送 `WINDOWS_SESSION_DISCONNECTED`，使 Viewer 进入 5 次/120 秒有界重试。契约见 `--rdp-attach-contracts`；实机窗口未测。 |
| Host 内钩子与 HostShell 共用 `rdp-attach.json`，可能两个附加者同时动作 | **已拆分**。Host 内钩子使用 `%LOCALAPPDATA%\RelaxDesk\rdp-host-attach.json`（仅无 HostShell 的便携/手动部署；仓库没有自动写入者）；HostShell 不再依赖无写入者的 `attach-policy.json`，而是用 Broker 安装记录中的机器锁屏授权做预检，并由 LocalSystem Broker 的 `rdp-attach-authorize` 复核。 |
| 守护进程开机自启任务 `RelaxDeskRdpAttachWatch` 默认不运行 | **保持禁用**。HostShell 路径验证通过后不需要它；`--rdp-attach-watch` 仅作为无 HostShell 部署的回退，仍以 `C:\ProgramData\RelaxDesk\rdp\watch.enabled` 为开关。 |
| 分辨率仍为 RDP 默认 1280×800，原尺寸未记录/恢复 | **已实现**：`SessionRdpAttach.RecordDisplaySize` 保存最近可用尺寸，附加时传 `--width/--height`。需要在目标机核对应用是否仍重排。 |
| 实机附加结论 | 早前提交在 192.168.1.3 得到 `Disconnected → Active`、控制台不变和 Viewer 端到端结果；`b419960` 后的本轮**没有**目标机登录，只有契约验证。 |
| Phase 2 `SessionProvider` 改造 | 未开始；在目标机通过本文第 5 节判据前不接入 Host 准入与 Broker 路由。 |

```powershell
dotnet build RelaxDesk.sln -c Release
dotnet run --project src/RelaxDesk.Tests -c Release --no-build -- --session-attachment
dotnet run --project src/RelaxDesk.Tests -c Release --no-build -- --loopback-relay
dotnet src/RelaxDesk.HostShell/bin/Release/net11.0-windows/RelaxDesk.HostShell.dll --rdp-attach-contracts `
  src/RelaxDesk.Host/bin/Release/net11.0-windows/RelaxDesk.Host.dll `
  src/RelaxDesk.Service/bin/Release/net11.0-windows/RelaxDesk.Service.dll
```

- `--session-attachment`：27 项规划/校验用例（策略、SID、会话状态、控制台、重复会话、RDP 监听、附加后不变量）。
- `--loopback-relay`：16 项中继与 `.rdp` 生成用例（仅回环、字节转发、端口拒绝、第二轮重连）。
- `--rdp-attach-contracts`：16 项 HostShell/Host/TLS/跨进程 Broker 契约，覆盖 Viewer 已连接时断开、附加先于租约重建、新 Viewer、停止抑制和撤销释放（合成 RDP 客户端/WTS，不注入真实输入）。
- 探针本身仍需要在目标 Windows Server 上以 LocalSystem 运行；本轮没有目标机登录，因此**没有新的实机附加结论**。早前提交的 192.168.1.3 结果仍见第 9 节，但不能当作当前提交的复测。
