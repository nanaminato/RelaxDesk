# 无人值守与 MSTSC 断开恢复

| 验收项 | 结果 |
| --- | --- |
| 显式接管活动 RDP 会话、外部 RDP 接回和接管中途失败后的恢复 | 通过 |
| 双向接管期间其他控制台会话保持不变 | 通过 |

## Windows 11 Home 物理控制台实测

2026-12-27，Windows 11 Home（Core，内部版本 26300），单屏 2560×1440，已授权 Android 手机。使用 Host `60e04c42`、现有系统服务 `c76119dc` 及包含 `a5455432` 画质修复的 Android ARM64 包。测试者在手机上输入 Windows 凭据并确认解锁后能操作桌面。

| 场景 | 结果 | 手机记录的连接尝试至首帧 |
| --- | --- | --- |
| 已锁屏时新建直连，Host 已修复，手机仍为旧版 | 解锁成功，同一连接恢复桌面 | 6.829 秒 |
| 连接中 Win+L，手机更新后直连 | 第一次自动重连成功，视频在 QUIC 与 TCP 间切换，控制连接保持 | 6.757 秒 |
| 连接中 Win+L，手机更新后控制和视频都使用中继 | 第一次自动重连成功，第 5 秒恢复码率，解锁后继续操作 | 6.727 秒 |

自动重连的数值不含锁定后约 1 秒的重试等待。每项只记录单次样本。两次更新后测试的锁屏采集均回退到 GDI，解锁后切换到 Windows Graphics Capture。没有验证锁屏 GPU 采集、冷启动、注销、UAC 或 Windows Viewer 的真实解锁。

复测时先确认设备仍有解锁权限，电脑旁有人能恢复，再分别测试连接前和连接中锁屏。保持锁屏壁纸，不在本机按键。通过手机检查登录框并等待至少 5 秒，再远程解锁并操作桌面。以 Android 的 `first_frame_presented` 确认实际路径，以 Host 的 `locked_console_worker_ready` 和同一连接的 `service_desktop_transition`、Broker 的 `service_input_gate=accepted` 和解锁事件交叉核对。仅凭 Windows 解锁事件不能证明远程输入生效。

## 未测试

- 断开后自动附加、真实 SSO、防火墙与 SCM 协作、另一用户占用控制台时的隔离，以及首帧和首次有效输入耗时。
- 当前版本的前台键盘、物理 GPU 空闲与呈现检查。
- Windows 注销、开机无人登录、Windows Home 其他显示配置和无显示输出分别验收。

## 断开后自动附加的预期顺序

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

## Windows Server 验收步骤

前置：Host 和 Viewer 来自同一提交/安装包；服务已安装并运行；Host 使用当前共享证书；Viewer 已通过密码认证并成为受信任设备；Host 设置中“无人值守”已为该设备授权“允许远程解锁 Windows”且仍在有效期内。记录 `query session`、`Get-NetTCPConnection -LocalPort 48200 -State Listen`、Host PID、`SHA256` TLS 指纹。可用 `scripts/rdp-session-acceptance.ps1 -Mode sessions` 取得会话/控制台快照；该探针的 `AttachRdp` 路径与 HostShell 自动附加是两条独立路径，实机验收以 HostShell 路径为准。

### 场景 A：关闭 MSTSC 前 Viewer 已连接

1. 用 MSTSC 以原授权用户登录原会话，记录原 WTS 会话 ID、控制台 ID；启动 Host 并开始共享；Viewer 连接，确认画面和键鼠。
2. 直接关闭 MSTSC 窗口（**不要注销**）。保持 Viewer 打开。
3. 观察 Viewer 是否在约 1–5 秒内自动重连并恢复画面和键鼠；期间可显示“正在重连”，但不应要求重新打开 MSTSC。
4. 在 Viewer 中点击/按键，记录 `input_first_applied` 或 `admin_input_first_forwarded` 的时间；记录 `first-frame after_connect_ms=`。
5. 核对 Host PID、监听端口、TLS 指纹未变；`query session` 中另一用户的控制台会话 ID、状态、所有者不变，且其桌面仍可正常操作。

通过条件：Viewer 无需 MSTSC 即恢复；原 Windows 用户仍登录；另一用户会话未变；Host/TLS 身份未变。

### 场景 B：断开后新发起 Viewer 连接

1. 先关闭 MSTSC（Viewer 未连接），确认原会话变为 `Disconnected`。
2. 再打开 Viewer，用同一受信任设备/密码连接。
3. 允许首次出现 `admission-desktop-unavailable-v5` 或短暂重连；最终必须在 120 秒/5 次预算内恢复画面和键鼠。
4. 记录与场景 A 相同的字段。

### 场景 C：桌面锁定

关闭 MSTSC 后若原会话处于锁定：

- 若 Windows 通过本机 RDP SSO 重新认证并解锁，Viewer 应直接看到普通桌面；记录该路径。
- 若仍停在 Winlogon 锁屏，当前版本没有为“已断开的 RDP 会话”提供 Viewer 内解锁：Host 的锁屏 Worker 只接受活动控制台（`IsActiveLockedConsole`），`admission-desktop-unavailable-v5`/`session-locked` 会持续。必须记录 `desktop_admission_blocked ... wts_state=0 locked=True active_locked_console=False`，并把它列为待实现项；不能把这条路径记为通过。
- 若目标是活动控制台锁定，按现有锁屏 Worker 流程由 Windows 验证凭据；解锁后同一 Viewer 连接继续，确认 `service_desktop_transition` 和新的显示代次。

### 场景 D：错误密码、未授权设备、停止与撤销

| 用例 | 预期 | 证据 |
| --- | --- | --- |
| 错误密码 | `PasswordRejected`；不建立桌面/不触发附加 | Viewer 端错误；Host `admission_closed`；无 `session_attach_started` |
| 未授权设备 | `denied-v2` / `HostConsentRejectedException`；不授权桌面 | Host `denied`；Broker 无 `rdp_attach_authorize allowed=True` |
| 显式停止共享 | 监听关闭；helper 退出；断开后不再附加 | `shell_session_attach_stopped`、`listener_closed`、`session_attach_suppressed` |
| 撤销机器锁屏授权 | 当前 helper 退出；新连接不能取得锁屏/附加；不再恢复 | `shell_session_attach_revoked`、`rdp_attach_authorize ... allowed=False` |
| 撤销设备信任 | 该设备重连被拒绝；现有会话结束 | `session_cancel source=device_revoked`；`HostConsentRejectedException` |

## 诊断

复现前按[故障排查与日志](../guides/DIAGNOSTICS.md#收集诊断)开启 Host、HostShell 和 Viewer 的文件诊断日志。期望日志包括 `%LOCALAPPDATA%\RelaxDesk\logs\host-shell.log`、`host.log`、`rdp-attach.log`，以及 Broker 和 Viewer 日志。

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
