# 身份验证器与首次设备无人值守授权（设计提案）

状态：已接入 Core、Windows Host / Viewer、Android Viewer 和 Broker。发布验收见下文。
审查基线：fd0e02e54e787faadfd25ab049e2f8fd3540ef8c。

实现以 b8d84e8 为基线。HostShell 在「设置」主页的登录设置下方提供身份验证器入口。停止共享后点击「启用」，扫码或手动添加密钥并输入验证码确认。点击「打开设置」可重新绑定。关闭开关后，陌生设备恢复本机批准。连接前须通过独立可信渠道向 Viewer 传递完整的 Host SHA-256 指纹。锁屏和断开 RDP 另须在系统服务设置中对对应设备和指纹取得机器授权。

Core 使用 Otp.NET 1.4.1，HostShell 使用 QRCoder 1.9.0。Windows 将策略版本、种子、已接受时间步和失败冷却期作为单个 DPAPI 值写入所有者的注册表配置，跨进程互斥提交。Broker 通过现有认证管道接收带期限的设备授权上下文，再以自身的单次挑战和机器配置复核权限。

运行 `dotnet run --project src/RelaxDesk.Tests -c Release -- --totp-admission` 检查验证码及消息校验，运行 `dotnet run --project src/RelaxDesk.Smoke -c Release -- --totp-policy-store` 检查 Windows DPAPI 配置、并发消费、拒绝回拨和配置损坏。完整客户端 TLS 回归位于 `RelaxDesk.Tests`。Windows Home / Server 双机、实际锁屏和断开 RDP 以及扫码应用兼容性仍需目标环境验收。

## 正式版本原则（不承担历史兼容）

本设计以正式发布版本为唯一目标，main 仅作为现状审查与可复用代码来源，不是兼容性契约。允许破坏性重构协议、配置、设备凭据、UI 与 Broker IPC；不保留旧协议解析器、双栈、兼容开关、历史凭据迁移或旧客户端回退。统一发布 Host、Windows Viewer、Android Viewer 和 Broker；版本不匹配直接拒绝并提示更新。开发环境旧配置可清除后重新绑定、配对；正式版本之后的升级策略另行制定。手动审批是正式产品的可选安全策略，而非历史兼容路径。所有下述阶段均为同一正式版本的交付门槛，不允许以阶段性实现作为正式完成。

## 目标与非目标

Host 所有者在本机主动绑定 Microsoft Authenticator、Google Authenticator 或其他 RFC 6238 应用后，可在外部新 Viewer 上凭现有账号密码、设备私钥证明及六位动态码完成首次授权，不再需要现场点击批准。无云账号、微软 API 或额外认证服务器。默认本机审批，只有所有者主动启用才允许无人值守。TOTP 不是 Windows 登录凭据，不替代 UAC、Broker 机器授权、会话所有者或桌面访问检查。禁止隐蔽远控、静默启用或修改系统策略。

## main 审查与接入点

- README.md、docs/guides/SESSION-ADMISSION.md：现有首次指纹核对、本机批准、撤销、密码修改清除信任、单会话接管契约。
- src/RelaxDesk.Host/Session/HostAdmission.cs：生产入口 Handle/Authenticate；TLS、设备证明、密码验证、AdmissionRateLimits、SingleSessionAdmission、Known、RequestConsent。当前在 sessions.Begin 后执行审批，新增交互应放在租约申请前，避免未知设备长期占用控制租约。
- 同文件 passwordAccess/ServiceDeploymentTrust.AllowsPasswordLockedConsole、StartLockedConsole、RequestDirectRdp 与普通桌面的 passwordAccess 自动批准分支：属于独立的机器授权路径，不能因新增 TOTP 而留下旁路；也不能把 TOTP 当作机器授权。
- src/RelaxDesk.Host/Session/HostConnection.cs：VerifyDeviceIdentity、ValidateRequest、RequestConsent；Run 是另一个入口，必须验证其生产可达性，统一策略或明确禁止其绕过。RequestConsent 的 WatchPeer 不接受审批期间额外消息，不能直接复用为 TOTP 交互。
- src/RelaxDesk.Core/Connection/SessionAdmission.cs：现有设备凭据由 Host RSA 签发，有效期 30 天；不是 bearer token，仍要求当前信任、密码和新鲜设备证明。可重构为统一设备信任记录及短期凭据，删除重复机制，不新增独立永久 token。
- src/RelaxDesk.Core/Protocol/Wire.cs、Connection/SessionClient.cs：重构为唯一正式版认证协议及异步交互回调。
- src/RelaxDesk.HostShell/Connection/HostWindow.cs、Settings/DeviceTrustUi.cs、Services/ServiceSettingsView.xaml：本机策略、信任管理与机器授权界面。
- src/RelaxDesk.Viewer/App.cs、src/RelaxDesk.Android/Networking/RemoteDesktopSession.cs、RemoteSessionActivity.cs：交互回调与取消；iOS 后续复用 Core 契约。以上 UI 接入点来自仓库搜索，实施时需逐文件复核。

## 策略与用户体验

Host 提供两种首次授权策略：本机批准（默认）；密码 + TOTP（显式开启）。已信任设备继续要求密码、设备证明和当前信任；启用 TOTP 时未知设备不得通过旧密码无人值守例外或旧客户端降级；如需保留本机批准，应由所有者在本机明确切换策略，而非远端请求降级。正式版本首次初始化不导入历史信任记录；后续策略切换须明确提示并允许清除当前信任。远端不能修改认证策略。

绑定：停止共享或使用受控配置事务；本机生成独立随机 160-bit seed，显示 otpauth://totp URI 二维码及手动密钥，输入有效码确认后原子启用。二维码仅在绑定窗口展示，禁止日志、遥测、剪贴板自动复制。每个 Host/所有者独立密钥。提供本机重新绑定、禁用、撤销设备和清除全部信任；操作需本机所有者授权，服务级配置继续遵循管理员授权。恢复通过本机重新绑定；如提供一次性恢复码须同等安全审计，不能成为仅凭密码的远程重置路径。

Viewer：校验 Host 指纹后输入账号密码；收到明确的 TOTP challenge 后显示六位输入、取消、超时及错误提示；默认仅本次授权，可显式选择记住设备。成功后显示 Host 审计记录及新设备通知；不保存验证码。首次 Host 指纹必须经独立可信渠道预先获取（例如绑定时记录或安全导入），不能把未经验证的首次 TLS 指纹直接接受后发送密码和验证码。Relay 机器码不是可信指纹来源。

## 准入状态机与协议

TLS/可信 Host pin → 有界解析与协议协商 → 设备挑战应答 → 密码与限流 → 读取策略及当前信任 → 未知设备 TOTP challenge/response 或现有本机审批 → 重新检查策略版本、撤销、停止共享、桌面权限 → 单会话租约 → 已授权会话。本机审批与 TOTP 均在租约申请前完成，统一授权状态机；等待不持有租约。未知设备在忙碌时拒绝，不因刚完成 TOTP 直接取得接管资格。ReconnectOnly 不触发新设备绑定，不自动弹码、不抢回会话。已信任设备接管保留明确确认、旧输入清理与撤销检查。

定义唯一正式版协议版本与明确的 challenge/response/result 消息；不协商历史认证版本，不保留可选 TOTP capability 降级分支。challenge 使用随机 nonce，绑定当前 TLS 连接、Host 指纹、已证明的设备指纹、认证尝试及策略版本；一次提交、有限期限（建议 60 秒），不允许跨连接重放。严格限制消息大小、字段和状态；无意外消息、明文回退或版本不匹配时自动批准。交互等待采用独立有界并发和取消令牌，不能占用密码工作 semaphore；保留正常已信任设备可用性。成功仅产生内部短期授权结果，不发放可独立使用的远端 bearer token。仅在最终准入成功且用户选择记住时原子登记设备信任，统一签发/撤销机制；失败或取消不登记。首次信任登记必须明确签发所需凭据，删除当前依赖 previous 的历史条件。

## 密钥与防护

RFC 6238：HMAC-SHA1、6 位、30 秒，接受当前及相邻时间步；使用可信 UTC 时钟，TimeProvider 注入测试。验证码以 ASCII 数字严格校验，固定时间比较。对同一 seed 已接受时间步做持久化、原子消费（跨进程/并发/重启），拒绝重复及回拨导致的重放；持久化失败即拒绝。随机 seed 用 RandomNumberGenerator；优先评估 Otp.NET/QRCoder 或现有依赖，审核许可证和供应链，不自造密码算法。

Host 所有者范围内 DPAPI 保护 seed，严格 ACL、原子写入；不得进入命令行、环境变量、普通 JSON 明文、日志或 Relay。策略损坏/密钥不可解密时 fail closed，不回退密码授权。认证配置与重放记录应有一致的事务/版本语义；重绑轮换 seed 并撤销旧认证尝试，建议清除旧设备信任。Broker 不读取 TOTP seed；需要跨进程授权时仅通过现有受保护 IPC 传递最小范围、短期、绑定设备/会话/策略版本的授权结果，机器策略仍独立检查。

复用 AdmissionRateLimits 增加 TOTP 专用全局、来源、账号、已证明设备维度及失败退避；建议每设备/账号 5 次失败后 5 分钟冷却作为初始可调参数，配合全局硬配额、容量限制和短期持久化失败状态，避免重启或换 IP/设备绕过。Relay 共享 IP 不应是唯一限流键；考虑全局锁定 DoS，提供本机恢复与合理配额。日志只记录结果、时间、设备指纹、原因类别；禁止记录密码、验证码、seed、二维码 URI。

## Windows 服务与网络边界

首次 TOTP 连接可以在普通桌面完成。已安装且启用 Broker 时，锁屏或断开的 RDP 会话另外要求管理员预先登记对应设备指纹和 Host TLS 指纹，Broker 核对调用者 SID、Windows 会话与新鲜设备证明后才允许启动受保护的辅助进程。旧的密码专用机器部署需要重新配置设备授权。Windows 登录和 UAC 保留各自的授权边界。

直连、Tailscale、P2P、Relay 共用同一 Host 准入策略；中转只转发端到端加密数据，不接触密码/seed/验证码，不作为信任签发者。所有媒体、文件、剪贴板和输入附件必须绑定已批准的会话票据。TOTP 不是抗钓鱼认证；指纹验证不可省略，未来可评估 passkey。

## 分阶段实施与验收

1. Core：策略、RFC 6238 测试向量、时钟/窗口、原子重放记录、密钥存储、限流及全新配置初始化测试。
2. Host：统一所有生产准入入口、严格版本校验、取消/超时、并发、策略变更与撤销；保持单会话接管和附件隔离。
3. Windows HostShell/Viewer：本机绑定/重置、扫码、首次输入、记住设备、审计、所有现有 locale 更新；Android 接入相同 Core 回调。
4. Broker 与 Windows 会话：删除仅密码旁路，统一受保护 IPC 授权契约，完成锁屏和断开 RDP 的受支持路径。
5. 正式发布验收：正确密码+码首次连接无需 Host 点击；错误密码不发 challenge；错误/过期/重放码拒绝；并发同码最多一次成功；重启、时钟回拨、损坏配置、撤销、停止共享、版本不匹配均 fail closed；未知设备不能抢占现有会话；已信任设备正常重连；指纹不符不发送秘密；已授权锁屏/断开 RDP 首次 TOTP 成功且未授权路径拒绝，Broker 路径不能绕过；直连及 Relay 等价；无未授权媒体或输入。验证 Microsoft Authenticator 与至少一种其他标准应用、Windows Home/Server 和 Android；记录实际测试环境，不宣称未实测通过。

### 实机复测步骤

1. Windows Home Host 使用默认策略，分别以 Windows Viewer 和 Android Viewer 连接。输入从 Host 本机获取的指纹，批准一次且保持「记住」未勾选。断开再连接时应再次出现本机审批。
2. 停止共享，用 Microsoft Authenticator 和另一种标准应用分别测试绑定。每次重绑后，等待下一时间步再连接。直连与 Relay 分别验证正确码、错误码、过期码、同码并发、错误指纹和取消。重复连接时分别验证未记住设备仍需动态码、已记住设备仅需现有登录凭据，以及关闭开关后陌生设备恢复本机批准。
3. 在 Windows 系统服务设置中授权指定 Viewer 设备和 Host 指纹。停止共享，清除 Host 受信任设备列表，再开始共享。分别从锁屏和断开 RDP 的源会话连接，验证首次 TOTP 完成后还须提供 Broker 挑战签名。使用第二个未获机器授权的设备重复测试，核查 Broker 未发放 Worker 租约。记录控制台被占用或 Windows 拒绝附加时的结果。
4. 验证共享期间撤销设备会结束活动连接。重新绑定或停止共享时取消待处理的授权请求。记录 Host 与 Broker 诊断，检查验证码和种子均未出现在日志中。

### 本地自动化结果

- Windows Release 解决方案和 Android x64 live-only APK 均已构建。Android 平台无关测试通过。
- Core 的 33 项 TOTP 检查及 62 项会话准入检查通过，覆盖本机 TLS 上的动态码确认、拒绝、取消和自动重连。完整协议、TLS、Relay 回归通过。
- 21 项 Windows DPAPI 检查通过，包括独立进程消费、冷却、回拨和损坏记录。127 项跨进程 Broker IPC 检查及 143 项模拟机器部署检查通过。
- HostShell 本机审批界面和合成 TLS 均已测试。实际 SCM 部署、双机锁屏、断开 RDP 和验证器扫码矩阵仍需实机完成。

参考：[RFC 6238](https://www.rfc-editor.org/rfc/rfc6238)、[现有准入规范](../guides/SESSION-ADMISSION.md)。
