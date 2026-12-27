# 无人值守与云服务器实现及验收

目标是在 Windows Home 和 Server 上，通过现有 RelaxDesk TLS、密码和设备信任进入明确授权的 Windows 桌面。在目标云服务器上，用户关闭 MSTSC 后应能仅从 Viewer 完成 Windows 解锁并控制普通桌面。

## 状态与所有权

| 状态 | 所有者 | 恢复条件 |
| --- | --- | --- |
| 手动共享意愿 | 当前用户的 HostShell | 明确开始或停止。会话、显示和 Worker 事件不清除意愿。 |
| 无人值守授权 | 管理员确认的机器配置 | 默认关闭。绑定 Windows 账户 SID、已获信任的设备与允许的桌面类型。撤销授权立即终止对应连接。 |
| 监听与 TLS 身份 | 受限网络进程 | 显式启用无人值守后随机器启动。服务监督进程，证书和设备信任独立于交互用户和 Host UI。 |
| Windows 会话 | Broker | 按 WTS 事件及会话快照核实原授权账户，验证会话身份和可用输入桌面，不跨账户自动切换。 |
| 显示与采集 | 会话 Worker 和媒体管线 | 输出或几何变化使旧画面失效。建立新显示代次后继续。无输出时向 Viewer 报告并保留监听。 |
| 输入授权 | 当前 Viewer 会话与独立输入 Worker | 绑定当前桌面、画面代次与 Viewer 授权。每次失效清理旧按键和鼠标状态，禁止旧输入重放。 |

## 实现顺序及退出条件

1. **监听与故障隔离。** MSTSC 断开、锁屏、显示消失和 Worker 退出不结束监听。继续覆盖活跃 Viewer、空闲和多用户三种场景。
2. **显示兼容。** 现有图形管线以 DXGI 为首选。对驱动不支持及输出暂缺走有界兼容路径。验证原账户的活动普通桌面、断开后的交互输出和控制台输出，分别记录捕获路径、HRESULT 和首帧。GDI 回退只能在 Windows 提供允许采集的桌面时使用。
3. **机器级无人值守。** 在受保护的机器配置中保存明确授权与设备信任，验证凭据或批准的迁移机制和撤销流程。网络进程使用受限身份和原有认证。LocalSystem Broker 只监督此进程及来自受信任部署的会话 Worker。手动共享和便携模式保留现有生命周期。退出条件为服务器无人登录、登录后切走、注销及重启均可完成同一 TLS 身份的验证。
4. **锁屏、登录和 Worker 切换。** 机器已授权的受信任设备才能取得真实 Windows 锁屏或登录画面。由 Windows 验证凭据，RelaxDesk 不保存 Windows 登录密码。锁屏权限与 UAC 分别验证，未知桌面或身份拒绝。回到普通桌面前废弃旧输入，释放状态，等待 Viewer 确认新画面。记录原会话、目标会话、Worker、退出理由、桌面与显示代次。
5. **Headless。** 优先使用平台现有输出。无输出时先确认云平台控制台与 Windows 会话的关系，再评估独立可选 IddCx 驱动。虚拟输出、驱动签名安装和 RDP 会话附加分别验收。

## 完整实机验收

覆盖 Windows 11 Home 实体机、Windows Server 本地机器或 VM、目标云服务器。记录每项的 TLS 可达性、Windows 会话、桌面、首帧、键鼠和恢复耗时。测试连接中锁屏、锁后新连接、空闲与活跃 Viewer 场景下断开 MSTSC、Windows 注销与重启、UAC 往返、输出移除恢复、多用户授权隔离、服务升级恢复和卸载。云端退出条件为无需再次打开 MSTSC，即可从 Viewer 完成 Windows 解锁并控制普通桌面。模拟 TLS、WTS 和媒体测试用于回归。

会话状态与排障步骤见 [MSTSC 断开故障与验收](../acceptance/RDP-DISCONNECT-INVESTIGATION.md)。

机器级锁屏授权写入 Broker 的受保护安装记录，默认为关闭。启用要求安装记录、当前服务注册和已验证的 LocalSystem Worker 部署全部一致。安装升级保留原账户的授权，移除 Worker 的升级清除该授权。生产 Broker 要求机器授权同时绑定 Viewer 设备指纹和 Host TLS 证书指纹，才能签发锁屏租约。

锁屏设备证明复用 Viewer 现有设备密钥，另用单独的签名域绑定 Broker 单次随机数与当前 TLS 证书。机器授权可附加 `--device <已受信任设备的指纹> --tls-pin <Host TLS 证书指纹>`，值须为 64 个大写十六进制字符。Host 保持原有密码和设备验证，仅对通过验证、仍受信任的设备请求锁屏证明。Broker 的本机管道只在两个指纹和受保护配置一致时发出挑战，也会在返回验证结果前再次读取配置。普通租约仍要求活动会话。锁屏证明请求可来自同账户仍存活的断开会话，并要核对请求进程、SID 和会话。

Broker 验证通过后，从 Windows 获取原会话登录账户和当前控制台 ID。仅当原账户匹配且控制台可用、未被占用时，才以普通协调进程的令牌调用 `WTSConnectSessionW`。Windows 控制调用的权限。Broker 在观察到原会话成为活动控制台且仍属于原账户后才返回成功。此路径已有会话选择契约，真实云平台能否完成附加仍待验证。

Broker 还核对请求进程、管道模拟令牌和 WTS 会话令牌的 Windows 登录实例。允许同一次交互登录的 UAC 关联令牌。附加、租约续期和安全注意序列均绑定原登录实例，重新登录所得的同一账户 SID 无法继承旧租约。 [Microsoft TOKEN_STATISTICS 文档](https://learn.microsoft.com/en-us/windows/win32/api/winnt/ns-winnt-token_statistics)

Windows 返回会话子系统忙（7024）时，Broker 在同一有界请求中重新验证授权和会话后最多重试两次。若 Windows 返回不支持将断开会话附加到控制台（7042），Viewer 会收到明确原因，该请求结束。只有附加获准后才进入捕获和输入启动。 [Microsoft Win32 错误码](https://learn.microsoft.com/en-us/windows/win32/debug/system-error-codes--6000-8199-)

原云服务器的 g02a288c 日志记录的是 `WTSDisconnected` 被桌面准入拒绝。该版本未执行上述附加路径，因此目前没有该机器实际返回 7042 的证据。

控制台附加成功后，如果普通 Host 暂时无法枚举显示输出，默认显示选择可由已授权的锁屏 Worker 在 Winlogon 桌面上枚举主显示器。Host 校验 Worker 返回的授权标识和显示拓扑，仍要求 Viewer 呈现当前代次的画面后才放行输入。显式显示器选择继续使用原有绑定。没有可用输出时，这条路径无法生成画面。

原会话附加后，Host 在同一锁屏请求中最多等待三秒，尝试枚举具有可追踪标识的输出。默认显示模式超时后可继续申请由 Worker 枚举的主显示器。该租约只允许访问 Worker 核准的主显示器。用户显式选定单个屏幕时，Host 在开始共享时记录该输出的稳定标识。此次恢复可以接受同一设备的新编号，同名替换或标识有歧义时继续等待。没有记录到原输出则拒绝恢复。媒体沿用同一份显示快照。没有合格输出时连接返回桌面不可用，原监听继续运行。

锁屏 Worker 租约必须承接同一条完成挑战的本机管道。Broker 在启动和每次心跳时重查机器授权与控制台会话，并从受保护的部署中启动 Worker。Worker 只认该活动控制台的锁屏范围。Host 用原 TLS 连接承接 Worker 的画面和输入。锁屏会话不授予剪贴板、文件和音频功能。解锁后同一连接可继续传送普通桌面，功能范围维持到连接结束。Windows 是否要求安全注意序列仍按目标机器的现有策略执行。

Windows 11 Home 锁屏后可能先在 Default 桌面显示系统锁屏壁纸。Broker 验证设备证明并确认原控制台后，普通权限 Host 复核该控制台仍锁定、前台程序为 Windows 系统目录下的 LockApp.exe，且没有按住修饰键或空格，才提交一次固定的空格按下和释放，请求显示登录框。此时不传送 Default 画面或远程输入。Worker 仍须独立核实 Winlogon 桌面。诊断日志中的 `locked_console_curtain` 只表示请求结果。锁屏连接协商 QUIC 时仅用它发送视频，控制保留在 TLS 上。

锁屏连接呈现画面后，Viewer 工具栏可显式请求 `Ctrl+Alt+Del`。请求经过当前输入代次和锁屏 Broker 租约，Broker 确认同账户控制台仍锁定才调用 Windows 的 `SendSAS`。Windows 根据现有系统策略决定是否处理，该 API 不返回实际送达状态。 [Microsoft SendSAS 文档](https://learn.microsoft.com/en-us/windows/win32/api/sas/nf-sas-sendsas)

锁屏 Worker 的首帧探测允许锁屏画面或桌面切换状态。Host 丢弃探测帧，等待 Viewer 确认实际呈现的显示代次后才接受输入。解锁过渡会清除旧输入代次。Broker 等到旧 Worker 确认退出才释放该会话的 Worker 槽位，退出无法确认时会记录并保留槽位。

Host 转发输入时会携带该 Viewer 显示代次对应的 Worker 代次。输入在等待本机管道写锁期间过期时直接丢弃。若 Worker 在写入后切换桌面，Worker 仍会用自己的当前代次拒绝旧输入。

核心自动化套件使用同一条固定证书的回环 TLS 连接验证锁屏设备证明、画面专用协商、两代独立可解码的合成画面，以及只有正确代次已经呈现后才准许对应输入。Broker 命名管道套件另行验证 Worker 首帧和输入转发。Windows 控制台附加与真实 Winlogon 输入仍需目标环境验证。

会话恢复契约调用生产 Broker 的等待与拒绝逻辑，通过模拟 WTS 返回值覆盖多步附加、暂时无控制台 ID、撤销授权、请求取消和其他账户或会话占用控制台。暂时无控制台 ID 时继续有界等待，只有原账户的原会话确认为活动控制台后才继续。

Windows Host 的 `--locked-console-transport-contract` 将设备证明、Broker 恢复决策、生产 Host 媒体、命名管道和 Viewer 协议串在一条回环 TLS 连接内。它验证锁屏首帧、解锁后新画面及两次确认后的输入，模拟 WTS、桌面和输入。此检查已加入源码与安装负载验证脚本。

普通桌面 Host 使用自动采集模式，先尝试 DXGI。若初始化返回设备不支持或找不到输出，或原生采集模块加载失败，改用 GDI 并写入 `capture_fallback`。锁屏采集使用独立 Worker，Windows 必须为恢复后的控制台提供显示输出。

## MSTSC 云服务器验收

新版 Viewer 在已建立的密码认证会话收到 Windows 锁屏或原会话断开通知后，会用已验证的 TLS 指纹和原设备凭据发起有界重连。重连重新经过 Host 准入及 Broker 锁屏授权。明确停止共享、被其他 Viewer 取代或 Windows 明确拒绝控制台附加时结束恢复。

1. 安装版本匹配的 Host 和 Viewer。在 Host 的服务设置中更新或修复 Broker，连接服务并开始共享。通过现有 RelaxDesk 用户名、密码和本机批准，将测试 Viewer 登记为受信任设备。
2. 在 Host 的「设置 → 无人值守」中选择受信任的 Viewer，勾选「允许远程解锁 Windows」，点击「启用无人值守」并确认 Windows 提权提示。Host 自动使用当前共享的 TLS 证书指纹。

   可以启用 [TOTP 设备准入](TOTP-DEVICE-ADMISSION.md) 处理首次连接。锁屏和断开 RDP 仍须预先由本机管理员授权该设备及 Host TLS 指纹。Broker 独立验证受保护的机器配置和设备私钥证明。

3. 保持 Windows 账户登录，断开 MSTSC。用已授权 Viewer 重新连接，确认出现 Windows 锁屏，输入由 Windows 验证的解锁凭据。通过**同一条 Viewer 连接**验证普通桌面的画面与键鼠。确认期间无需重新打开 MSTSC，锁屏连接中也没有剪贴板、文件和音频通道。
4. 保存 [MSTSC 日志](../acceptance/RDP-DISCONNECT-INVESTIGATION.md)。成功时应能关联 `locked_console_device_verified`、`locked_console_session_recovered`、`locked_console_worker_ready` 和 `service_desktop_transition`，并确认原 Host PID 没有改变。如果生产环境拒绝附加，保存 `locked_console_recovery_failed` 的 Win32 错误码以及当前控制台、原 WTS 会话和 Broker 版本。
5. 验证密码错误和未授权设备不能触发恢复。点击「关闭无人值守」，再验证旧锁屏租约终止且新连接不能取得锁屏权限。

## 登录前访问与桌面接续

配置步骤见[无人值守](../guides/SERVICE-SETUP-UI.md#无人值守)。默认关闭。部署收据中的 Boot 记录绑定 Windows 账户、最多 12 个 Viewer 指纹和各自的可选到期时间、权限、TLS 指纹、监听及可选中继目标。旧单设备记录兼容读取。每次保存核对旧授权 ID 并生成新 ID，旧会话不可复用授权。锁屏与登录前访问分别检查。管理员确认后，单独的受保护文件保存经机器范围 DPAPI-NG 加密的证书和密码校验数据。只有 SYSTEM 和管理员有文件读取权限。撤销、卸载、移除 Worker 或改为手动启动时清理开机凭据。启用登录后恢复时，登录启动项为当前用户 Run 下的 RelaxDesk.Host.SignIn，普通共享只在授权与本机启动配置仍匹配时恢复。

登录前由 SCM Broker 检查物理控制台。无用户令牌必须同时有明确的空 WTS 用户名。系统已恢复锁定会话时，要求授权 SID 与该次登录实例匹配。Broker 用禁用额外特权的 LocalService 令牌启动独立监听进程，凭据只发给通过本机管道核对过的子进程。监听进程验证密码和设备签名，Broker 再独立发起绑定 TLS 指纹的单次设备挑战。两次验证通过后才在控制台启动受保护的 Worker。服务自身不采集或处理网络媒体。

Worker 只允许本次授权的 Winlogon 输入桌面，采集前后以及输入提交时复查。复用现有锁屏握手、访问门、显示呈现确认与 Worker 代次。控制台改变、身份改变、授权撤销或离开登录桌面时结束访问，普通共享需要全新连接。登录前阶段使用独立 TCP/TLS 视频票据，主屏无损 Deflate，最多 8,294,400 像素。限制登录阶段的协议和媒体通道，禁用 UDP 和跨账户控制。Android 即使为普通桌面选择了 H.264，也可单独协商登录画面的 Deflate 解码。

设备 ID 中继默认关闭。Host 用用户目录密钥签发绑定目录服务器、代理公钥和 Host TLS 指纹的委托。机器加密文件额外保存此委托和代理私钥。目录检查原设备签名、代理证明、已注册设备和原指纹，只允许登录前进程续报在线状态及接收中继，禁止使用委托注册、撤销或更换 TLS 身份。普通目录私钥留在原账户。目录能力探测使用 `GET /v1/directory` 的 `SignInRelay`。

允许登录后接续时，开机监听在通过两次设备证明后，用登录批准包中的可选 `SignInGrant` 标记当前开机授权 ID。该 ID 不是登录凭据。Windows 切换时 Worker 可能直接退出，Viewer 在已建立的登录连接发生传输中断时即可开始等待，无需依赖最后一个控制包。Viewer 不为登录画面生成缩略图或重连截图。Windows 与 Android Viewer 固定原 TCP 地址或原中继目录和设备 ID，并固定 Host TLS 指纹，在同一窗口内用原 RelaxDesk 登录信息、设备密钥及 `ReconnectOnly` 重新认证。重连携带同一授权 ID，旧监听只报告桌面尚未就绪，不会再次启动登录 Worker。

普通 Host 复核已信任设备、部署收据中的开机授权 ID、账户 SID、设备和证书指纹，要求本机物理控制台已解锁，并在批准时再次检查。Viewer 必须收到匹配 ID 的普通桌面批准，才建立全新的媒体和附件通道。新连接丢弃旧输入队列，显示就绪后再接受输入。等待最多 120 秒，传输失败逐步退避，收到临时准入状态后进一步降低重试频率。用户取消、验证失败、明确拒绝或被其他 Viewer 取代时停止。已登录的锁屏会话仍可沿用原连接解锁。

运行 `dotnet run --project src/RelaxDesk.Viewer -c Release -- --signin-handoff-contracts` 在交互式 Windows 桌面验证真实 Viewer 窗口、回环 TLS、模拟登录断开、桌面延迟就绪、第二次设备证明、桌面呈现与新输入。测试只在回环模拟端收取输入，不操作 Windows 登录界面。

运行 `dotnet run --project src/RelaxDesk.Smoke -c Release -- --signin-contracts` 验证机器加密回读、回环 TLS、密码、设备证明、实际视频解压和输入屏障。该用例模拟控制台、Broker 决策和输入。另用 `--session-contracts` 检查登录作用域和安全桌面采集权限。实机验证还需核对登录前后证书一致、服务停止后监听退出、断开后按键释放、权限撤销和升级清理。

构建 Release 的 Tests 和 Smoke 后，运行 `dotnet src/RelaxDesk.Tests/bin/Release/net11.0/RelaxDesk.Tests.dll --signin-relay src/RelaxDesk.Smoke/bin/Release/net11.0-windows/RelaxDesk.Smoke.dll`，使用回环 HTTPS/WSS 和模拟控制台验证登录前中继。

## 未测试

自动附加和锁屏恢复按[无人值守验收](../acceptance/UNATTENDED-RDP-ACCEPTANCE.md)复测。注销、开机无人登录、Windows Home 物理桌面、无显示输出均需独立验证。
