# 无人值守 MSTSC 断开：修复与验收记录

更新：2026-11-29。分支：`unattended/rdp-attach-recovery`（基于 `b419960`；修复提交 `7644dcd`）。目标：同一提交的 Host 和 Viewer，在 Windows Server 2022 上验证原用户保持登录、关闭 MSTSC 后，已授权 Viewer 无需再次打开 MSTSC 即可恢复画面和键鼠。

> 状态：**源码修复与契约验证完成；目标 Server 2022 实机退出条件尚未取得证据。** 本轮没有获得目标机的登录方式，不能把模拟/契约结果写成实机通过。第 5 节是可直接执行的实机步骤、第 6 节是要保存的字段和日志、第 7 节列出缺失证据和未闭环项。

## 1. 本轮结论

从第一个实际失败点修起。近三次提交（`a3e2890`、`4298779`、`f94911d`）已经加入：拆分附加开关、保存原显示尺寸、把桌面不可用视为可重试、Broker 审批 loopback 附加、以及会话代理协议放行新动作。对照当前源码和 `docs/INDEPENDENT-SESSIONS.md`，本轮确认的首个实际失败点是：

1. **HostShell 的附加路径被一个没有写入者的文件关闭。** `SessionRdpAttach.Enabled()` 读取 `C:\ProgramData\RelaxDesk\rdp\attach-policy.json`，但仓库、安装器和服务设置 UI 都没有创建/更新这个文件。管理员实际授权的“无人值守锁屏访问”记录在 `C:\Program Files\RelaxDesk\Broker\broker-install.json`（`LockedConsoleEnabled`、`Owner`、设备/TLS 指纹），也就是 Broker 在 `rdp-attach-authorize` 中检查的同一份机器记录。因此正常按 UI 授权后，`EnsureAsync` 在到达 Broker 审批前就返回 false，不会启动 loopback RDP，Viewer 只能反复收到 `admission-desktop-unavailable-v5`。
2. **租约清理可能丢失 Windows 断开原因。** 如果 loopback RDP 在 HostShell 处理 Broker 撤销之前已把会话恢复为 `Active`，旧清理逻辑看到“当前桌面可用”就走了普通 `DISCONNECT`，Host 不能把 `WindowsSessionDisconnected` 发给 Viewer；Viewer 不会进入有界重连，表现为“Host 已拒绝/会话结束”。
3. **Viewer 的自动重连没有覆盖租约交接窗口。** 自动重连携带 `reconnectOnly=true` 和设备凭据；旧会话还在释放输入时，Host 会回 `admission-pending-v5` 或 `admission-busy-v5`。`ConnectionRecovery.CanRetryDesktop` 只把 `admission-desktop-unavailable-v5` 当作可重试，Viewer 在第一次 pending/busy 就结束，跨不过文档中记录的 2–4 秒断开→附加→租约重建窗口。
4. **显式停止/撤销授权后不释放附加。** `StopSharing` 只停止 Host，不释放 HostShell 启动的 mstsc helper；撤销机器授权后 helper 仍可让会话保持 Active。这违反“显式停止或撤销授权后不能继续恢复”。

对应的最小修复见第 3 节。修复后新增的契约覆盖第 4 节；实机验证仍待第 5–7 节。

## 2. 预期时间线

```
MSTSC 关闭
  → WTS 会话进入 WTSDisconnected（连接状态 4）
  → Broker 收到 WTS 事件 4，撤销协调/输入租约
  → HostShell 250 ms 轮询发现 session-not-active
  → Broker rdp-attach-authorize：校验管道身份、会话 ID、非控制台、机器授权
  → 仅回环 TCP 中继 + 私有桌面 mstsc（本会话 SSO）
  → 会话重新 Active；Host 进程、监听端口和 TLS 证书不变
  → HostShell 重建协调租约（service_lease_recovered）
  → Viewer 收到 WindowsSessionDisconnected 后按 1/2/4/8/8 s 有界重试
  → 旧会话释放期间允许 pending/busy 重试
  → 新会话 TLS/设备/密码验证通过，首帧，首次输入
```

## 3. 源码修复

| 文件 | 修复 |
| --- | --- |
| `src/RelaxDesk.HostShell/Services/SessionRdpAttach.cs` | 删除对无写入者 `attach-policy.json` 的依赖；预检改为当前用户对应的机器 `LockedConsoleEnabled` 记录，真正的授权仍由 LocalSystem Broker 的 `rdp-attach-authorize` 复核（管道身份、WTS 会话、非控制台、机器策略）。增加可测试的会话/策略/授权/端口/客户端接缝。新增 `Maintain()` 周期复检、`Stop(suppress)`、`Allow()`；拒绝或不可用时输出明确日志。 |
| `src/RelaxDesk.HostShell/Services/ServiceCoordination.cs` | 租约结束时根据失败原因、当前桌面状态和 `SessionRdpAttach.IsAttached` 判断是否为 Windows 会话转换；即使附加已先完成也发送 `WINDOWS_SESSION_DISCONNECTED`，让 Viewer 进入有界重连。协调循环和重试循环调用 `Maintain()`；`DisconnectService` 释放附加。 |
| `src/RelaxDesk.Core/Connection/ConnectionRecovery.cs` | `admission-pending-v5` 始终可重试；`admission-busy-v5` 仅在 Viewer 已经处于桌面恢复中时可重试。仍受 5 次/120 秒窗口约束，不改变认证、设备信任或接管规则。 |
| `src/RelaxDesk.HostShell/Connection/HostWindow.cs` | `StartSharing` 清除显式停止抑制；`StopSharing` 释放 helper 并抑制再附加。 |
| `src/RelaxDesk.HostShell/Services/ServiceSetupUi.cs` | 成功撤销机器锁屏授权后立即释放正在持有的 loopback 附加。 |
| `src/RelaxDesk.Viewer/App.cs`、`src/RelaxDesk.Host/Media/VideoHostSession.cs` | 增加 `first-frame after_connect_ms=`、`input_first_applied` 证据行，供实机记录首帧和首次有效输入；不改变输入路径。 |
| `scripts/verify.ps1` | 新增 `--rdp-attach-contracts` 步骤。 |

没有修改 TLS、证书固定、密码/设备验证、管理员授权、Windows 登录或 UAC 策略。

## 4. 契约验证

环境：Windows 11 Home 26200（不是目标 Server 2022）、.NET SDK `11.0.100`。本机另安装了 `RelaxDeskBroker`，但契约使用独立的 `--pipe-contract-server` 进程，未修改已安装服务。C++ 原生模块由 MSVC 19.51（VS 18 BuildTools）以 CMake/Ninja 构建；本机默认的 Visual Studio CMake 生成器无法识别该工具链，因此 `scripts/verify.ps1` 使用已构建的 `build/native/Release` 并加 `-SkipBuild`。托管构建使用仓库固定的 SDK 11.0.100。

```powershell
dotnet --version
# 11.0.100

# 原生模块：在 vcvars64.bat 环境中用 Ninja（本机唯一可用的 C++ 工具链）
# cmd /c "call "<VS>\VC\Auxiliary\Build\vcvars64.bat" && cmake -S src/RelaxDesk.Native -B build/native-ninja -G Ninja -DCMAKE_BUILD_TYPE=Release"
cmake --build build/native-ninja --config Release --parallel

dotnet build RelaxDesk.sln -c Release -p:RelaxDeskNativePath=build/native/Release/RelaxDesk.Native.dll
# 0 warnings, 0 errors

# 本机是远程/非交互桌面，显式跳过需要前台窗口的键盘契约和需要物理 GPU 空闲
# 时序的 render-test/GPU smoke；其余 WPF 契约全部执行。
.\scripts\verify.ps1 -Wpf -SkipInteractiveInput -SkipPhysicalGraphics -SkipBuild -NativeBuildDirectory build/native
# VERIFY_EXIT=0
```

本轮结果（以 `build/verify-wpf.log` 为准）：

| 检查 | 结果 |
| --- | --- |
| 托管 Release 构建 | 0 警告、0 错误 |
| 核心/协议/TLS/本地化 | `PASS 14832` |
| Session attachment 规划 | `PASS 27` |
| Loopback relay / `.rdp` | `PASS 16` |
| Session admission（含错误密码、reconnect 拒绝） | `PASS 48` |
| Broker 跨进程 IPC | `PASS 122`（含 `rdp-attach-authorize` 拒绝路径） |
| WPF service contracts | `PASS 27` |
| **新增 loopback attach 契约** | `PASS 15` |
| WPF worker recovery | `PASS` |
| 密码登录/首次批准/设备撤销 | `PASS` |
| WPF error-details/pipeline/viewport/display/topology/input/pointer/audio/history/statistics/video/toolbar/UI/HWND | `PASS`，见日志 |
| 键盘前台契约 | `SKIP`（显式 `-SkipInteractiveInput`；本会话没有可置前台的交互桌面） |
| 物理 GPU `render-test`/`gpu-*` | `SKIP`（显式 `-SkipPhysicalGraphics`；本机 VM 的 GPU idle 时序不满足；不属于 attach 路径） |

不跳过时会先在 keyboard focus（无法置前台）和 `gpu-idle`（`gpu_draw_submit_p50_ms=660.44`、1 帧）失败；两者都是环境/物理测试，不是本轮改动引入的回归。

新增 `RdpAttachVerification` 使用真实 Host 进程、真实 TLS/媒体和真实跨进程测试 Broker，只把 WTS 快照、RDP 客户端和 Broker 授权替换为可控替身，验证：

1. Viewer 已连接时收到 `WindowsSessionDisconnected`；
2. 附加发生在协调租约重建之前；
3. 同一 Host 的 generation、监听端口和 TLS 身份不变；
4. 租约恢复后新 Viewer 能重新连接并收到首帧；
5. `StopSharing` 释放 helper 并抑制再附加；
6. 撤销机器授权后 helper 被释放，断开状态不再被重新附加。

它不能证明：真实 `mstsc`/SSO 在目标机可重新附加、真实 WTS 控制台关系、Winlogon 解锁、真实键鼠注入、另一用户控制台不受影响。

为让 `scripts/verify.ps1 -Wpf` 在本机给出完整结果，另外修正了三处**与本功能无关的测试夹具**（不改变产品行为）：

- `ServiceSetupSmoke` 用中文子串匹配一条已经是英文的服务删除错误；改为与语言无关的英文子串，并给检查失败信息加上源码行号。
- `SessionUnavailableSmoke` 在读取终止包前可能先收到音频/文件/剪贴板的 `component-unavailable-v5` 通知；现在跳过这些可选通知，只断言真正的 `session-ended-v2` 原因。
- `ErrorDetailsVerification` 的“无效端点”夹具用了合法 DNS 标签，实际走到登录校验而不是配置错误；改为包含空格和 `!` 的无效主机名，保持“无网络配置诊断”的原意。

## 5. 实机验收矩阵（Windows Server 2022）

前置：Host 和 Viewer 来自同一提交/安装包；服务已安装并运行；Host 使用当前共享证书；Viewer 已通过密码认证并成为受信任设备；Host 设置中“无人值守锁屏访问”已授权该设备（`LockedConsoleEnabled=true`）。记录 `query session`、`Get-NetTCPConnection -LocalPort 48200 -State Listen`、Host PID、`SHA256` TLS 指纹。可用 `scripts/rdp-session-acceptance.ps1 -Mode sessions` 取得会话/控制台快照；该探针的 `AttachRdp` 路径与 HostShell 自动附加是两条独立路径，实机验收以 HostShell 路径为准。

### 场景 A：关闭 MSTSC 前 Viewer 已连接

1. 用 MSTSC 以原授权用户登录原会话，记录原 WTS 会话 ID、控制台 ID；启动 Host 并开始共享；Viewer 连接，确认画面和键鼠。
2. 直接关闭 MSTSC 窗口（**不要注销**）。保持 Viewer 打开。
3. 观察 Viewer 是否在约 1–5 秒内自动重连并恢复画面和键鼠；期间可显示“正在重连”，但不应要求重新打开 MSTSC。
4. 在 Viewer 中点击/按键，记录 `input_first_applied` 或 `admin_input_first_forwarded` 的时间；记录 `first-frame after_connect_ms=`。
5. 核对 Host PID、监听端口、TLS 指纹未变；`query session` 中另一用户（如 `codexdev`）的控制台会话 ID、状态、所有者不变，且其桌面仍可正常操作。

通过条件：Viewer 无需 MSTSC 即恢复；原 Windows 用户仍登录；另一用户会话未变；Host/TLS 身份未变。

### 场景 B：断开后新发起 Viewer 连接

1. 先关闭 MSTSC（Viewer 未连接），确认原会话变为 `Disconnected`。
2. 再打开 Viewer，用同一受信任设备/密码连接。
3. 允许首次出现 `admission-desktop-unavailable-v5` 或短暂重连；最终必须在 120 秒/5 次预算内恢复画面和键鼠。
4. 记录与场景 A 相同的字段。

### 场景 C：桌面锁定

关闭 MSTSC 后若原会话处于锁定：

- 若 Windows 通过本机 RDP SSO 重新认证并解锁，Viewer 应直接看到普通桌面；记录该路径。
- 若仍停在 Winlogon 锁屏，本轮源码**没有**为“已断开的 RDP 会话”提供 Viewer 内解锁：Host 的锁屏 Worker 只接受活动控制台（`IsActiveLockedConsole`），`admission-desktop-unavailable-v5`/`session-locked` 会持续。必须记录 `desktop_admission_blocked ... wts_state=0 locked=True active_locked_console=False`，并把它列为待实现项；不能把这条路径记为通过。
- 若目标是活动控制台锁定，按现有锁屏 Worker 流程由 Windows 验证凭据；解锁后同一 Viewer 连接继续，确认 `service_desktop_transition` 和新的显示代次。

### 场景 D：错误密码、未授权设备、停止与撤销

| 用例 | 预期 | 证据 |
| --- | --- | --- |
| 错误密码 | `PasswordRejected`；不建立桌面/不触发附加 | Viewer 端错误；Host `admission_closed`；无 `session_attach_started` |
| 未授权设备 | `denied-v2` / `HostConsentRejectedException`；不授权桌面 | Host `denied`；Broker 无 `rdp_attach_authorize allowed=True` |
| 显式停止共享 | 监听关闭；helper 退出；断开后不再附加 | `shell_session_attach_stopped`、`listener_closed`、`session_attach_suppressed` |
| 撤销机器锁屏授权 | 当前 helper 退出；新连接不能取得锁屏/附加；不再恢复 | `shell_session_attach_revoked`、`rdp_attach_authorize ... allowed=False` |
| 撤销设备信任 | 该设备重连被拒绝；现有会话结束 | `session_cancel source=device_revoked`；`HostConsentRejectedException` |

## 6. 证据字段与预期日志

记录：Server 2022 build、Host/Viewer 版本、原 WTS 会话 ID、控制台 ID、Host PID、监听端口、TLS SHA-256、开始/断开/附加/租约恢复/首帧/首次输入的时刻。

期望日志（`%LOCALAPPDATA%\RelaxDesk\logs\host-shell.log`、`host.log`、`rdp-attach.log`，以及 Broker/Viewer 日志）：

```
shell_sharing_intent enabled=true source=user
shell_session_attach_started session=<id> rdp_port=3389 client_pid=<pid>
shell_session_attach_ready session=<id> elapsed_ms=<ms>
shell_service_lease_ended source=session-not-active
shell_service_lease_recovered
shell_session_attach_stopped        # Stop Sharing
shell_session_attach_revoked        # 撤销机器授权
shell_session_attach_disabled       # 策略关闭或未授权
session_cancel source=shell_windows_session_disconnected
session_end ... reason=...
input_first_applied
admin_input_first_forwarded
first-frame after_connect_ms=<ms> width=<w> height=<h> transport=<t>
rdp_attach_authorize session=<id> allowed=True
wts_session_change session=<id> event_type=4 leases_revoked=True
```

关联要求：`session_attach_ready` 早于 `service_lease_recovered`；`session_cancel source=shell_windows_session_disconnected` 与 Viewer 的 `reconnect-wait`/`first-frame` 在同一时间线；Host PID/端口/TLS 前后一致；`query session` 中另一用户会话不变。

## 7. 缺失证据与未闭环项

- 未取得 Windows Server 2022 目标机的登录方式，本轮没有实机追加/首帧/键鼠证据。
- 真实 `mstsc` 回环 SSO、Server 2022 的 RDP 客户端行为、Windows 防火墙和真实 SCM Broker 未验证。
- 已断开的 RDP 会话若保持锁定，Viewer 内 Winlogon 解锁未实现；需要会话内 Worker/安全桌面路径，不能由当前控制台 Worker 代替。
- 另一用户占用控制台时“其会话不受影响”只有规划器/契约覆盖，没有目标机实测。
- 首帧/首次有效输入的实机耗时未测。
- 以下按用户要求作为**独立验收项**，留到本轮闭环后推进：Windows 注销、开机无人登录、Windows Home、无显示输出（headless）。
