# Adaptive Connectivity / 自适应连接架构

状态：P0-A 已进入源码，P0-B 已加入 Windows 和 Android 设备记录迁移、手工地址离线直连、受控目录候选查询及获准会话的短期候选缓存。审查基线 main 19b0ad34a3445ba9e1e45b6664073b3cd3464200。本文补充 [P2P-RELAY-DESIGN](P2P-RELAY-DESIGN.md)。

## 自动模式选路概览

以下两张图分别说明控制连接如何选路，以及会话获准后的画面如何切换路径。自动选路时序适用于已固定 Host 指纹、具备直连候选且配置了 Relay 的设备。

```mermaid
flowchart TD
    A["Viewer 读取设备记录"] --> B{"是否已有固定的 Host 指纹？"}
    B -->|否| C["从主入口连接 · 核对指纹并完成首次授权"]
    B -->|是| D["优先探测手工地址、缓存或目录提供的候选"]
    D -->|"550 ms 未决，或提前全部不可达"| R["建立 Relay 控制流并校验 Host TLS"]
    D -->|"直连通过 Host TLS 校验"| W["选出一条控制连接"]
    R -->|"Relay 先验证通过时，最多等 40 ms 让直连优先"| W
    W --> S["在获选路径提交登录凭据、设备证明或审批请求"]
    D -->|"仍有效的候选出现证书拒绝"| X["终止本次连接"]
```

```mermaid
flowchart LR
    A["控制连接已获准"] --> Q{"QUIC 视频绑定成功？"}
    Q -->|是| V["QUIC 视频"]
    Q -->|否| T{"直连 TCP 视频可用？"}
    T -->|是| C["直连 TCP 视频"]
    T -->|否| R["使用原控制路径提供备用视频"]
    C -.->|"直连中断且已绑定 Relay 备用流"| F["收到 Relay 关键帧后切换"]
    V -.->|"UDP 中断且已绑定 Relay 备用流"| F
```

## P0-A 当前实现

- Host 界面默认选择 `auto`，点击「开始共享」后优先尝试一个双栈 TCP listener。双栈 socket 不受支持时分别尝试同端口 IPv4/IPv6 listener，系统缺少 IPv6 时使用 IPv4。显式 `0.0.0.0`、`::` 及具体地址保留各自绑定范围，也可用来回退到旧的监听范围。端口冲突仍报告启动失败。服务辅助的共享沿用 Host 界面启动入口。
- 两个 listener 共用同一认证限额、批准流程和单会话仲裁。IPv4-mapped 对端按 IPv4 记录和限流。QUIC 继续按 TCP 连接的具体目标地址独立绑定，ICE 使用现有回环桥。操作系统防火墙规则由部署环境管理。
- 已批准会话的 TCP 候选沿用 v1 的 8 条限制。活动地址按地址族和地址范围交错排列，区分私网、共享地址段和其余可发布地址。共享地址段不用于识别 VPN。排除自动候选中的 wildcard、multicast、link-local 和 loopback。Windows 网络事件立即使快照失效，500 ms 安静期后在下一次读取时推进代次，未收到事件时快照最长复用 30 秒。代次仅用于本地快照和诊断。
- Host 诊断记录 listener 地址族、双栈状态、TCP 候选数量、ICE 原生组件启动、STUN 配置状态、过滤后的 host/srflx 数量及提名结果。STUN 未产生反射候选时保留观察结果，超时本身无法判定 NAT 类型或 UDP 被封。

验证入口为 `dotnet run --project src/RelaxDesk.Tests -c Release -- --host-listen` 和 `--loopback-relay`。物理验收时使用相同 Host 端口分别从 IPv4、IPv6 Viewer 连接并核对同一 TLS 指纹，走完首次批准、桌面、输入和断开。分别在显式 IPv4、显式 IPv6、IPv4-only 和双栈环境验证 TCP 与 QUIC，并在切换网卡后核对后续连接的候选代次。记录首帧、附加通道、丢包回退和资源用量。

Windows Viewer 的 `--file-reattach-contracts <Host.dll> <output> ipv6` 和 `--control-fallback-contracts <Host.dll> <output> ipv6` 使用只绑定 `::1` 的合成 Host，检查固定证书、一次审批、实际呈现、文件续传或 QUIC 控制故障后回到原 TLS，并正常断开。角色包验收在系统支持 IPv6 时执行两项检查。

## 1. 基线与问题

- Core/Connection/HostListenAddress.cs 已解析 0.0.0.0 与 ::；Core/Transport/DirectTcpCandidates.cs 已按 dualMode 收集活动网卡地址。不能据此断言所有 Host 入口均默认双栈，实施前检查实际 TCP、QUIC、服务启动参数和防火墙。
- DirectTcpCandidates.Send/Receive 使用 direct-tcp-candidates-v1，最多八个地址，映射候选最多四个，排除 IPv6 link-local。Probe 并行执行固定证书的 TLS 探测，预算 900 ms，同类 TCP 候选的排序窗口为 40 ms。
- Windows/Connection/SavedComputerStore.cs 的 SavedComputer.Validate 强制 Endpoint 与 Relay 二选一，TrustKey 也按入口区分；格式 1 有原子写入、备份和大小限制。Android/Storage/ConnectionStore.cs 需同步审查迁移，不能假定其格式相同。
- Core/Transport/LibjuiceIceVideoPath.cs 已使用 libjuice 公网 UDP socket 和 loopback MsQuic 桥，保留 NAT 映射；不另造 ICE。现有设计文档记录 650ms STUN 初始等待、1s 收集、3s 提名、3s QUIC 绑定，STUN 可配置；实际失败原因需要日志及跨 NAT 实测，不能归咎于某一参数。
- 现有设备 ID 先经 TLS 控制完成审批，再交换 ICE 与 TCP 候选；支持直连 TCP 视频、ICE QUIC 视频及部分可靠流，Relay 视频回退和 reconnect-only TCP 恢复。已有 UPnP 映射只读查询。现有 Android 网络变化恢复优先 Relay。不得将已有能力重复实现。

## 2. 产品目标

一个设备一张卡片，手工 IP/域名、LAN、Tailscale/ZeroTier、全球可达 IPv6、映射 IPv4、ICE UDP 和 Relay ID 可并存。Relay ID 是发现入口，不意味着数据必须中转。默认自动、可禁止 Relay、强制指定路径；保留无服务器的离线直连。无需集成 VPN 客户端，不引入账号系统，不改变桌面授权/UAC。Windows 与 Android 共用选路策略，平台层负责网络事件。

## 3. 设备记录与信任

Windows 设备库首次读取格式 1 时在写入锁内重新读取并原子升级至格式 2。迁移保留每条记录的 GUID、主入口及原信任键。格式 2 可保存额外手工地址和经过身份绑定的目录别名。别名的 Host 指纹须与记录绑定的指纹一致。迁移和备份恢复可用 `dotnet run --project src/RelaxDesk.Tests -c Release -p:RelaxDeskIceTests=true -- --device-profile-migration` 验证。

Windows 连接和在线检查使用已保存的目录别名。主目录入口无法连接时，Viewer 在总计 12 秒的预算内按顺序尝试同一 Host 指纹的别名。认证失败会终止该次选路。Relay 创建会话时以 HTTP 403 报告目录 ID 不匹配，以 HTTP 404 报告当前无法为该设备创建会话。旧版 Relay 对这两种情况都返回 404，Viewer 会按入口不可用处理。选中的目录承载同一会话的 Relay 附件，内部 TLS 仍校验原 Host 指纹。Windows 设备编辑器可为已有固定 Host 指纹的设备添加或删除别名，添加时核对目录返回的 Host 指纹。Android 已读取并验证目录设备保存的别名，连接和重连使用同一选路策略。Android 目录设备编辑器支持把查询到的同指纹入口加入别名列表，并在保存前删除别名。

在 Windows 设备编辑器中可逐行保存最多 15 个备用 `host:port`。已有证书指纹时，共享会话客户端最多同时探测 4 个直连地址，初始总预算为 900 毫秒。TLS 指纹匹配后复用获选的 TLS 控制流，并使用同一个实际地址和端口建立独立业务通道。所有探测只执行 TLS 握手，密码、设备证明和批准只走获选控制流。没有固定指纹时仍从主入口走首次连接流程。所有直连超时或不可达时走主入口。遇到证书不符且没有通过固定校验的候选时终止连接。

固定指纹的主机名解析到 IPv4 和 IPv6 时，按 DNS 顺序启动首选地址族。首选探测成功即交接，提前失败则立即尝试另一地址族，仍在探测时最多等待 200 毫秒便并行尝试另一地址族。只有完成固定指纹校验的 TLS 流可以获选。先完成 TCP 握手但证书不符的地址仍允许同一主机名的其他已解析地址通过校验。`--loopback-relay` 使用同端口、不同证书的 IPv4 和 IPv6 监听验证此规则。

网络代次在拨号期间变化时，失效的历史地址和该代次查询到的目录候选不会获选。已保存的主地址和手工备用地址仍可在通过固定证书校验后获选。`--loopback-relay` 覆盖历史候选在 TLS 握手后失效、手工地址随后获选的情况。

Windows 设备列表也计入已固定指纹的备用地址。目录查询与直连状态检查可并行，整次设备检查最多 3 秒，每轮最多同时进行 4 个网络探测。备用地址必须通过 TLS 指纹核对和现有 Host 状态协议才能报告在线。目录不可用时仍可由备用地址确认在线，修改备用地址会使之前的状态失效。可用 Viewer 的 `--device-manager-contracts` 验证。

经已批准的 Relay 会话收到 TCP 候选，并成功绑定证书固定的直连视频后，Viewer 在内存中为该设备记录保留一个地址，最长 5 分钟。目录设备采用已验证候选直接建立控制会话并完成授权及附件绑定后，也会更新该地址和有效期。下次建立会话前可优先验证该地址。缓存由设备 GUID 和 Host 指纹共同约束，Windows 网络地址变化或 Android 默认网络变化会失效，删除设备或重置信任也会清除对应条目。后续连接照常验证证书并完成设备授权。可用 `--host-listen` 验证失效逻辑，用 `--relay-host <Host.dll>` 验证获准会话发现地址、目录离线后复用和更新有效期。

两端设备编辑页可查看仍有效的最近验证地址。Android 在读取前核对当前默认网络，并在允许直连的列表探测中使用该地址。它只显示在编辑页的只读说明中，不会写入手工地址列表。

Android 默认网络的接口、IP 地址、前缀或默认网关改变时，即使系统保留原网络句柄，也会清除旧的直连提示并更新缓存代次。其他网络的链路报告和列表顺序变化不会失效该缓存。`--host-listen` 验证旧代次的拨号结果无法重新写入缓存，以及同一 IP 下更换网关会清除旧提示。

Android 在默认网络链路变化后重新检查设备列表。已出画的会话使用现有去抖与控制心跳检查原路径，探测成功时继续使用该路径。`--quic-streams` 覆盖同一网络句柄下的地址和网关变更、首帧前抑制通知及旧网络回调。

Windows 和 Android 的设备编辑器均可保存连接路径偏好。Windows 的主直连地址与 Relay 设备可以同时保存；自动模式会同时准备可达的直连（包括局域网）与 Relay，直连不可用时使用 Relay。旧设备默认使用「自动」。「仅直连」允许尝试主直连入口、备用地址和符合身份的缓存地址。只有设备 ID 且缺少已验证直连地址时，该模式报告所需路径不可用。「仅 Relay」要求已配置目录入口，通过 Relay 建立控制及业务通道，并停用直连和 ICE 探测。「指定直连地址」只拨号一个保存的 `host:port`，支持 IPv4、括号内 IPv6 和主机名。首次信任可在原主直连入口上完成，指定其他地址前需要已有 Host 指纹。控制连接以实际连通的 IP 绑定后续业务通道；指定地址不可用时结束该次尝试。强制模式在重连时继续生效，Windows 的设备在线检查也遵循该偏好。视频的 TCP/UDP 设置沿用各自的会话协商。

Android 首次读取旧设备数组时将其提交为格式 3 文档，为每条记录生成独立 GUID，并保留原地址、目录、用户名、STUN 配置和已确认的证书指纹。密码仍使用原入口对应的密码存储。直连和目录编辑器都能保存备用地址，同样由 Core 根据已确认的证书指纹选路。Android 需要本地网络许可时才尝试备用直连地址、目录直连候选和 ICE。拒绝授权后仍可使用主目录及已保存的 Relay 别名。迁移合同测试可用 `dotnet run --project src/RelaxDesk.Android.Tests -c Release` 运行。

建议 Core 定义 DeviceProfile、EndpointCandidate、PathObservation（命名可调整）。本地 profile GUID 与已验证 Host 身份分离；以现有 Host 指纹/设备密钥证明绑定身份，目录别名由 origin + server UUID + device ID 组成。地址只是提示，不是信任依据。候选包含地址/端口/协议、来源、网络范围、发现时间、过期时间、网络代次；历史成功路径保存有限的 RTT、失败分类及时间，不持久化 ICE 密码、票据或临时映射。手工地址与动态地址分开，动态地址过期不删除手工配置。不同 Host 指纹绝不自动合并，证书变更必须走明确的重新信任流程。

Windows 格式 2 原子迁移格式 1：保留 GUID、名称、用户名、凭据引用、收藏、缩略图、偏好、目录及备份；原 direct/relay 各成为一个入口，不能凭相同 IP/名称合并。审查 DeviceTrustStore、ConnectionHistory、ViewerCredentials、ComputerConnectionUi、Android ConnectionStore；将凭据与已验证设备关联，未经验证的候选不发送密码。迁移失败保留原文件，测试重复迁移、删除备份、损坏恢复及旧信任键映射。

## 4. 双栈与候选发现（P0）

候选查询使用独立的 v2 挑战和签名域，签名绑定随机挑战与 Host 证书指纹。桌面登录证明不能用于候选查询。旧 Host 未识别该查询时，Viewer 仍可走常规 Relay 登录。

由 Host 自动提供的 TCP 候选在 Viewer 拨号前再次过滤，拒绝回环、带作用域的 IPv6、链路本地和已废弃的 IPv6 站点本地及 IPv4 兼容地址。手工配置的地址仍按正常的固定证书连接流程处理。

ICE 与 TCP 共用字面地址范围检查。ICE 还会拒绝声称来自 STUN 的回环反射候选，IPv4 映射地址会在去重前规范化。

已固定 Host 指纹的自动目录连接可通过临时 Relay 控制流查询候选。公开目录查询只返回身份绑定。候选查询使用端到端固定证书的 TLS，Host 在有限时间内验证 Viewer 对随机挑战的签名，再检查授权列表和撤销状态。查询不会创建桌面会话。Viewer 优先尝试手工或缓存地址，并在正常 Relay 控制连接准备就绪时沿用原有的竞争窗口。获选直连仍需匹配固定证书并完成普通登录。Host 本机契约可用 `--candidate-query-check` 验证，`--relay-host <Host.dll>` 覆盖经 Relay 查询、拒绝未知设备和错误指纹，以及对获准候选建立固定证书的直连。

默认自动监听 IPv4+IPv6，优先验证 IPv6Any DualMode 的实际行为，平台不支持时独立 IPv4/IPv6 listener；避免重复绑定和端口不一致。保留用户指定单地址/接口的限制，QUIC 与 TCP 分别验证，不自动扩大防火墙权限。IPv6 不可用时 IPv4 正常工作。正确处理 IPv4-mapped、IPv6 scope、临时地址、ULA、VPN 路由；link-local 仅本链路且使用本机 scope，不跨目录发布。排除 wildcard、loopback（测试除外）、multicast、无效端口。不能仅凭 100.64/10 判断 Tailscale，结合接口及实际路由；无需调用 Tailscale API。

网络地址/可用性变化去抖约 300–1000ms，生成新 network generation，撤销旧动态候选并重新收集；Android 复用 AndroidDefaultNetworkWatch，Windows 使用 NetworkChange。限制候选总量（初始 16，按地址族/来源保留配额），按实际路由、网络匹配、近期成功和地址有效期排序。LAN 可用经认证的局部发现或缓存；禁止广播凭据和稳定身份秘密。目录只向获准连接的 Viewer 提供短期候选，不公开私网拓扑。首次未信任连接仍走现有审批；已信任设备可经受控目录挑战获取绑定身份、nonce、有效期的候选，或直接使用本地缓存；候选交换与审批不能互相绕过。目录不主动拨号客户端地址。

Host 枚举候选时隔离单个网卡的读取错误，仍收集其他正常网卡的地址。`--host-listen` 使用模拟消失的网卡和正常回环网卡验证此行为。

## 5. 统一连接调度（P0）

自动模式下，已固定 Host 指纹且有直连候选的设备先探测直连。如果直连在 550 ms 内没有结果，Viewer 开始 Relay 控制通道的建立和 TLS 校验。直连提前全部不可达时立即开始 Relay。Relay 先完成固定指纹校验时，最多再等待 40 ms 让接近同时完成的直连优先。两条路径都只在被选中后才发送密码、设备证明和审批请求。强制模式及指定 Relay 的恢复沿用各自的选路限制。

连接落选时会取消探测并关闭已经建立的流。新 Relay 服务端支持通过 Viewer 会话密钥签名取消已领取的预留，取消签名使用独立的操作标识。旧服务端仍按既有超时释放未配对的预留。若预留响应未送达 Viewer，也由服务端超时回收。具体成功率、首帧延迟和容量影响仍需实测。

`--loopback-relay` 使用可控定时器验证 550 毫秒的直连优先期和 40 毫秒的选路窗口，并覆盖直连提前失败、直连在窗口内获选以及取消时关闭临时 Relay 流。

媒体协商优先使用已绑定的 QUIC，并取消备用直连 TCP 视频探测。QUIC 无法绑定时，可使用验证通过的 TCP 候选，再由原控制路径提供备用视频。TCP 建连耗时只用于同类 TCP 候选排序。QUIC RTT 保留用于统计，跨协议评分需要同类测量数据。

Relay 控制会话的直连 TCP 视频完成绑定后，新建的文件、剪贴板和音频附件优先使用该地址。每条附件单独验证 Host 固定证书，建立 TLS 失败时可在发送票据前回到 Relay。直连剪贴板流中断后，已协商重接功能的 Viewer 可通过 Relay 重接，保留会话内去重状态。每轮重接最多等待 30 秒，认证失败立即终止，已用于绑定的票据不再发送。已协商文件续传的 Windows Viewer 可在直连文件流单独中断时发起有界 TCP 重连。`--relay-host <Host.dll>` 覆盖直连附件、仍可响应的 Relay 控制流与故障后的文件续传。

支持 `tcp-video-fallback-v2` 的两端可以在直连 TCP 视频绑定后，为同一会话预先绑定一条 Relay 视频备用流。备用流使用单独的短期一次性票据和原 Host TLS 指纹。直连中断后，Viewer 从备用流收到新关键帧再更新路径状态，原控制流继续工作。若同时协商后台 ICE，Host 在成功写入首个 Relay 视频帧后启动提名，后续 UDP 路径中断仍能回到同一备用流。`--relay-host <Host.dll>` 覆盖直连中断和 Relay 关键帧恢复，`--relay-direct-tcp-then-ice <Host.dll>` 还覆盖 ICE 升级及再次回退。

备用连接在发送绑定票据前遇到传输故障或超过 4 秒连接时限，Viewer 会在原控制流上放弃该备用流。Host 取消待绑定连接并继续提供已认证的直连画面。身份不匹配和绑定拒绝仍按认证错误处理。`--relay-standby-unavailable <Host.dll>` 模拟 Relay 暂停接收视频连接，并验证直连视频和业务通道继续工作。

双方协商 `tcp-video-standby-keepalive-v1` 时，Viewer 每 10 秒通过原 TLS 备用流发送一次保活。直连 TCP 或 QUIC 视频活跃期间均可维持备用流。保活与回退请求串行写入，两秒内无法写入即关闭备用流。关闭视频时取消保活。`--relay-direct-tcp-then-ice-idle <Host.dll>` 在 Relay 空闲上限设为 30 秒时维持直连视频至少 35 秒，再切断直连并验证原备用流仍能传输关键帧。

使用账号及设备证明的后台 ICE 会话也协商同一保活能力，包括先经 Relay 出画和故障后通过 TCP 重连的会话。首次本机审批的旧握手继续使用原编解码器列表。`--relay-background-ice-idle <Host.dll> initial|reconnect` 在 30 秒 Relay 空闲上限下，让后台升级后的 UDP 视频运行至少 35 秒，再验证原 TLS 视频流能恢复画面。

建议 Core/Transport 下 ConnectionOrchestrator、CandidateGatherer、PathMonitor，复用 DirectTcpCandidates、DeviceRelayTransport、SessionClient、ConnectionRecovery、ICE/QUIC 附件；不让 UI 或媒体直接选路。状态 Discover -> Probe -> Verify -> Admit -> Active -> Recover/Upgrade -> Closed。并行探测不等于并行登录：先验证 Host 证书及路径可用性，单一赢家提交密码/设备证明/审批，输家取消并释放 socket、票据和容量。Relay 信令与数据路径分开。

自动选路在释放落选连接期间仍响应用户取消。取消后关闭准备采用的连接和任何迟到完成的候选，避免向会话交付已取消的入口。`--loopback-relay` 用可控任务覆盖这一时序。

Relay 获选后仍须等待直连探测退出。如果此时直连探测报告仍有效候选的证书拒绝，关闭临时 Relay 流并终止连接。`--loopback-relay` 验证该竞态下不会交付 Relay 流。

落选连接释放完成后，Viewer 在交接前再次核对缓存和目录候选的网络代次。如果代次已变，关闭旧候选并重新探测设备记录中的显式地址，再按连接偏好处理未命中。显式地址仍需通过原 Host 证书校验。

当前候选的证书拒绝仍终止本次连接。探测结束时重新检查被拒绝候选的有效性，旧网络候选的拒绝不会阻断当前路径的回退。清除缓存时同时匹配探测使用的网络代次、指纹和地址，避免迟到的拒绝删除更新的已验证路径。`--loopback-relay` 覆盖证书拒绝后候选失效，`--host-listen` 覆盖网络变化、同代地址替换与当前候选撤销。

初始可调策略：历史可达路径、LAN、VPN 立即探测；IPv6/IPv4 交错约 150–250ms，ICE 同步启动（获准交换后）；Relay 信令立即启动，约 500–1000ms 可启用数据兜底，不等所有直连失败。TCP 探测预算按历史 RTT 调整，初始 0.9–3s，后台有界继续。每设备并发拨号初始 4–8，整体限制并发及总时限。首个安全可用路径建立会话，近同时成功时优先稳定直连；以同类应用层 RTT、丢包、抖动、可用带宽、历史成功率及中转成本评分，不直接比较 TCP connect 时间与 QUIC RTT。无样本不假装精确。强制路径不静默回退，禁止 Relay 不发送中转业务数据。身份不符立即拒绝，认证拒绝不重试其他入口绕过。

## 6. 提高打洞成功率（P0/P1）

Host 与 Viewer 在现有能力列表中协商 `ice-refresh-v2`。双方支持时，任一侧初次候选收集尚未结束，可在原已认证控制流上补发一次候选快照。libjuice 复用原 ICE agent 和 UDP socket，本地补收最多等待 350 ms。接收方验证消息顺序和 ICE 凭据一致性后使用更新的候选。未协商此能力时仍使用原 v1 单轮交换。原生回环测试在首轮快照产生后才回复 STUN，以验证迟到的反射候选仍能参与提名。

ICE 候选按地址族和来源分组，在 IPv4/IPv6 的 host 和 srflx 组间轮流取候选。每组内部优先保留较高的 ICE 优先级，并按规范化后的 IP 和端口去重。初始与补发快照都使用相同限额，最多 24 条、少于 4096 个 ASCII 字节。读取本机原生描述时允许更大的暂存缓冲区，发包前仍收敛到现有线格式上限。局部链路地址、带本机 scope 的 IPv6 地址和 IPv4 保留地址在 ICE 交换中会被过滤。可用 `--ice-candidates` 验证混合地址族与候选拥挤场景。

先加阶段诊断：native load、STUN DNS/可达性、host/srflx/prflx 候选数、地址族、ICE nomination、QUIC TLS/bind、Relay fallback。区分无 STUN 配置、无反射候选、UDP 被阻、超时、身份拒绝；不要从一次失败推断 NAT 类型。检查双方安装包是否实际包含并加载匹配 ABI 的 libjuice/MsQuic。

Windows Host 的 `ice_recovery_gather` 记录后台尝试序号、候选收集结果、耗时和筛选后的 host/srflx 与 IPv4/IPv6 计数。`srflx=0` 表示该轮快照没有可用反射候选，需结合 `ice_agent` 的 `stun_configured` 和后续提名结果判断。计数日志不含候选地址或 ICE 凭据。

复用 libjuice 同一公网 socket 做 STUN、检查、数据；双端同时准备，通过已认证控制信令交换 ICE credentials、generation 和 ready，处理重复/乱序及取消。审查固定版本 API 对 trickle ICE、候选回调、end-of-candidates、peer-reflexive、ICE restart、PAC 的支持；若不支持，先使用有界完整收集/重试或评估升级，不虚构 API，不自写不完整 ICE。将前台快速回退与后台 ICE 生命周期分离：Relay 已出画仍允许探测，后台预算初始 40s（依据 RFC 8863 默认事务超时 39.5s，按实现与实测调整），成功即结束，网络变化或用户取消立即释放。避免在所有当前候选失败时过早终止。保持活跃 NAT 映射，初始空闲 keepalive 15–25s 加抖动，按库行为与实测调整，避免重复心跳。

可用 RELAXDESK_STUN_FALLBACK_HOSTS 配置逗号分隔的可信 STUN 主机。主节点和备用节点合计最多使用四个唯一主机，共用 RELAXDESK_STUN_PORT（默认 3478）。初始 agent 从首个节点开始，后台尝试按会话尝试序号轮换。每轮使用独立 agent，地址不跨轮次复用。IPv4/IPv6 反射候选的实际可达性需按网络验证。多 STUN 不是严格 NAT 的万能解法。公网 IPv6 优先探测但仍受防火墙限制。P1 可选 UPnP/NAT-PMP/PCP 自动映射：默认关闭，明确用户授权，最小端口、短租期、续租及退出清理，仅操作自身创建的映射，保留现有只读发现。P2 评估 TCP simultaneous-open；端口预测不作为默认策略，不扫描端口。双方严格 NAT 或 UDP 被封时保证 Relay 可用，不承诺 100% P2P。

## 7. Relay 到直连升级与恢复（P1）

Windows 与 Android 支持协商 `ice-recovery-v2`。自动模式的 Relay 控制会话先通过 TCP 发送首帧，再在后台通过原获准的控制流交换候选。每次 ICE 提名上限为 40 秒，后续尝试至少间隔 15 秒。QUIC 使用相同的 Host 固定证书和本次尝试的一次性视频票据。Viewer 收到新路径上序号更新的关键帧后才呈现 QUIC 画面，原 TCP 视频流在会话内继续作为备用。

Windows Host 收到网络地址或可用性变化通知时，取消尚未提交的后台 ICE 尝试并释放该轮探测 socket。若提议已发送，Host 先有界等待旧回执，再按重试间隔重新收集候选，避免同一 Viewer 同时处理两轮提名。旧回执按原尝试序号处理。`--relay-background-ice-network-change <Host.dll>` 注入网络变化，验证第二轮使用新票据和更新的序号，在原会话收到 QUIC 关键帧，且切断新 UDP 路径后仍能回到原 Relay。物理网卡切换仍需双机验证。

已升级的 QUIC 视频路径如果连续 750 毫秒无法把下一个分片交给 MsQuic，Host 会请求 TCP 关键帧并回退。成功提交分片会重新开始此计时，单帧总发送期限仍是 2 秒。初始 QUIC 和 TCP 路径沿用原期限。

这一阶段升级视频通道。控制、输入、文件、剪贴板和音频仍沿用初始授权通道。后台提名失败时继续播放 TCP 视频，已升级的 UDP 路径丢失时回到原 TCP 视频。Host 设置 `RELAXDESK_DISABLE_BACKGROUND_ICE=1` 可恢复启动时的原 ICE 协商。原生验证入口为 Windows 测试包的 `--relay-background-ice <Host.dll>`，同时覆盖升级、拒绝升级和 UDP 丢失回退。

Windows 和 Android Viewer 从自动模式的直连故障中使用 TCP 重连时，可协商 `quic-after-direct-tcp-reconnect-v1`。在新的已授权会话写出 TCP 首帧后，Host 延后约 5 秒尝试直连 QUIC 视频，使用原固定证书和一次性媒体票据。控制保持在本次重连建立的 TCP 流。旧 Host 忽略新能力，显式 TCP 模式不请求升级。`dotnet <RelaxDesk.Smoke.dll> <Host.exe> --direct-quic-reconnect upgrade` 验证 TCP 首帧、视频升级和原控制心跳，`legacy` 与 `tcp` 分别覆盖旧 Host 和未请求升级。

Windows 角色包默认附带 libjuice、许可证和源码链接，包验证会实际加载 DLL 并运行候选收集。Android 的 ICE 构建使用 `RelaxDeskRequireIce=true` 检查目标 ABI 的原生库和随附通知，构建步骤见 [Android Viewer](../guides/ANDROID-VIEWER.md)。

用启用 `-p:RelaxDeskIceTests=true` 的 Windows 测试程序执行 `dotnet <RelaxDesk.Tests.dll> --relay-background-ice-disabled <Host.exe>` 可验证后台 ICE 回滚。客户端仍请求后台恢复，测试仅在子 Host 进程中关闭该能力，确认首次审批后通过初始 ICE 获得证书固定的 QUIC 首帧，并在 UDP 中断后回到同一已授权 Relay 会话。测试目录需有匹配 Host 的 `RelaxDesk.Native.dll`，并用 `RELAXDESK_ICE_LIBRARY` 指向包内 `juice.dll`。

先完成 P0 的新连接选路，再做活跃会话迁移。会话身份独立于 transport；复用现有 reconnect-only、QUIC 可靠流、附件票据及视频回退机制。设计版本化 path-offer/accept/commit/abort，绑定 session ID、双方身份、generation、短期一次性票据；新路径完成 TLS 和业务通道验证后才提交，旧路径保持至双方确认。每代只有一个有效控制写入者，禁止重复输入；切换释放按键/鼠标状态或按现有清理规则重建，视频丢弃旧代队列并请求关键帧，音频/剪贴板去重，文件用已有续传票据和偏移校验。不能安全迁移的通道先保留原路径，或明确有界重连，不宣称无感。

Windows Viewer 与 Host 协商 `control-fallback-v1` 后，初始 QUIC 控制流失效时可以回到同一会话最初已认证的 TCP/TLS 控制流。Host 退役旧控制流并释放已按住的键鼠输入，再在备用流上确认切换。切换保留原控制序号窗口，发送结果未知的旧消息不重放。`--control-fallback` 验证已到达旧流但写入返回失败的消息不会重复送达；`--relay-control-fallback <Host.dll>` 验证原生 QUIC 控制断流后 TLS 应答、输入释放及原 QUIC 视频继续；WPF 的 `--control-fallback-contracts <Host.dll> <output>` 验证实际界面会话。

在自动模式下，支持 `direct-control-migration-v1` 的 Relay 控制会话可使用已验证的直连 TCP 视频地址准备新控制流。新连接单独校验原 Host 指纹，并绑定同会话的短期一次性票据。Host 成功发送首帧后，通过原控制流提出切换；Viewer 接受后等待提交，Host 释放按住的键鼠再启用新流。控制序号窗口沿用原会话，Relay 控制保留为备用。`--relay-direct-control-migration <Host.dll>` 覆盖 Relay 到直连，以及直连中断后回到原 Relay；两次切换都沿用视频和文件连接。当前每会话最多主动迁移一次。

运行 `dotnet <RelaxDesk.Tests.dll> --relay-direct-control-migration <Host.dll> <RelaxDesk.Viewer.dll>` 可验证同一流程的 WPF 表现。测试启动本机 HTTPS/WSS Relay 和合成画面的 Windows Host，记录一次授权并等待工具栏显示直连控制。测试只关闭直连控制流，随后检查工具栏更新为 Relay、原视频和文件通道仍在、窗口继续呈现新帧，并检查会话正常结束。工具栏测量包含界面刷新耗时。跨设备与物理桌面测试需在目标机器上另行执行。

核心测试入口 `--control-fallback` 还覆盖直连流准备完成后、迁移提议发出前已经关闭的情况，确认双方仍可在原 Relay 控制流上完成一次请求和应答。

`--relay-direct-control-bind-loss <Host.dll>` 在 Host 消费一次性票据后延迟一秒，再在发送绑定应答前中断直连。测试验证视频在该准备阶段结束前已收到首帧，随后原 Relay 控制流正常应答。候选连接与绑定共用最多 5 秒预算，普通控制消息等待准备结果以保持原协议顺序。传输中断或用尽该预算时保留原会话，收到无效绑定应答时拒绝认证。

`--relay-direct-control-idle <Host.dll>` 将 Relay 空闲上限设为 30 秒。控制迁到已验证的直连 TCP 后，测试持续读视频并在直连控制上定期验证心跳，至少维持 35 秒。之后只切断直连控制，验证原 Relay 控制可以应答，视频和文件连接仍保留在同一会话内。

`--relay-direct-control-standby-loss <Host.exe>` 先停止备用 Relay 桥，验证活动直连仍可应答、出画和读取文件列表。随后关闭直连控制，验证双路径失效时选择有界的 TCP 恢复。重新启动 Relay 桥后，测试沿用原 Host 指纹和 Viewer 设备证明，以 reconnect-only 方式恢复控制与视频。回环 Host 的本机审批由测试脚本提供。

`--relay-direct-control-wpf-reconnect <Host.exe> <Viewer.exe>` 对相同故障顺序运行 WPF 的实际会话恢复流程。窗口保留直连直到第二条控制路径中断，随后自动选择固定指纹的 TCP Relay，并等待新画面、路径标签及控制心跳 RTT。回环 Host 仍由脚本提供本机批准，重连请求须使用原 Viewer 设备证明。

`--relay-direct-control-wpf-file-reattach <Host.exe> <Viewer.exe>` 在 WPF 控制迁到直连后单独切断正在上传的文件通道。测试确认同一个上传任务改走 Relay，从已有字节偏移继续，最终文件 SHA-256 一致。原直连控制和视频流继续工作，全程只批准一次。

角色包可用 `scripts/verify-role-packages.ps1` 的 `-TestsApplication <RelaxDesk.Tests.dll>` 选项验证直连控制迁移。该检查直接启动从 ZIP 解压的 Host 和 Viewer EXE。

加上 `-VerifyAdaptiveIce` 还会验证 Host 切网后的原生 ICE 重试、UDP 中断后的原会话回退，以及关闭后台 ICE 后仍可通过初始 ICE 出画。用 `-p:RelaxDeskIceTests=true` 构建 `-TestsApplication`，测试程序目录需放入与 Host ZIP 一致的 `RelaxDesk.Native.dll`。脚本从解包的 Host 目录为测试加载 `juice.dll`，结果写入同一份报告。

Host 的 `--direct-control-ticket-contract` 使用固定证书的本机 TLS 验证附件路由。格式错误和跨通道的绑定不会占用待绑定控制槽，重复绑定及已消费票据在槽移除后均被拒绝。角色包验证也执行此检查。

用 `dotnet <RelaxDesk.Tests.dll> --relay-direct-control-legacy-host <旧版 Host.exe>` 验证混合版本。测试客户端照常提供迁移能力，确认旧 Host 忽略该能力后仍可完成审批、通过直连 TCP 出画，并在原 Relay 控制流上应答。2026-12-04 在 Windows Server 本机回环使用角色包 `0.4.2-roles.20261203-233456.g832ecc6` 通过该检查。同轮反向检查 `--relay-direct-control-baseline <新版 Host.exe>` 使用角色包 `0.4.2-roles.20261204-033159.gd0f6787`，客户端省略迁移能力，直连 TCP 视频与 Relay 控制仍通过。该轮新版 Host 从审批到首帧为 494.6 ms（本机合成桌面单次样本）。

在启动 Host 的进程环境中设置 `RELAXDESK_DISABLE_DIRECT_CONTROL_MIGRATION=1`，可让新会话在协商时关闭这项主动迁移。清除变量并重新启动 Host 即可恢复默认行为。认证、授权、直连视频和原有 QUIC 回退仍按各自的能力协商。用 `--relay-direct-control-disabled <Host.exe>` 验证作用范围，角色包测试在提供 `-TestsApplication` 时也运行该用例。

Android Viewer 在允许本地候选的自动模式中也会请求直连 TCP 控制迁移，并在支持可靠 QUIC 流时协商 QUIC 控制回退。提交切换时释放本地按住的输入状态，HUD 每秒按实际控制路径更新，即使画面静止也会刷新。Android 真机验收需使用已授权 Host，分别验证首帧后迁移、只断开直连控制后的 Relay 回退，以及触摸或按键在切换后正常释放。

双方协商 `control-standby-keepalive-v1` 时，Viewer 在 QUIC 控制流活跃期间每 10 秒向原 TCP/TLS 备用流发送保活。此消息只用于维持备用连接，不进入按键鼠标或业务控制队列，也不消耗控制序号。`--relay-control-fallback-idle <Host.dll>` 把 Relay 空闲上限设为 30 秒，等待至少 35 秒后依次切断 QUIC 控制和视频，验证两条备用流接管后仍能收到控制回执和视频关键帧。

协商文件续传的 Windows Viewer 会在传输故障后短期保留队列，只有重连后的 Host 指纹和文件范围都匹配时才恢复，并保留原任务 ID。Host 将续传记录绑定到已证明的 Viewer 设备指纹，其他设备无法认领或删除该记录。用户结束或耗尽重连预算时释放队列。启用真实剪贴板文件来源的 Host 会话仍不协商续传。可用 `--relay-host <Host.dll>` 验证合成 Host 的 Relay 上传中断、非零偏移续传及 SHA-256 完整性，`--file-resume-contracts <output>` 覆盖跨设备票据拒绝及 Windows 文件队列接管。

正常文件客户端在空闲时每 5 秒发送已有的文件协议心跳，维持 Host 的 30 秒读期限。`--relay-direct-tcp-then-ice-idle <Host.dll>` 启用真实文件客户端，静置至少 35 秒后在原通道执行首次上传并核对内容，等待期间无需目录请求。目录列表和创建目录遇到传输故障时立即向上层报告，复用同一套有界恢复判定。

已有文件续传权限的会话可协商 `file-recovery-v1`。Host 检测到文件传输连接中断后，通过原控制流提供一次性的文件重接票据。Viewer 重新校验 Host 指纹，在独立文件连接上绑定票据，再按原设备身份、文件范围和散列续传。重接最多尝试一次，连接预算为 8 秒。`--relay-file-reattach <Host.dll>` 断开直连上传，验证通过 Relay 从非零偏移续传、SHA-256 一致、原视频及控制连接仍在使用，并检查重复提议会被拒绝。WPF 使用原队列的恢复状态接管新文件连接。

`RelaxDesk.Viewer --file-reattach-contracts <Host.dll> <output>` 通过 WPF 文件队列发起上传并关闭原文件连接。当 Host 先检测到断流时，Viewer 将原文件客户端标记为传输中断，再接管队列，保留已确认的续传偏移。测试核对任务 ID、非零偏移、SHA-256、持续出画和单次批准；Windows 角色包验证也执行该场景。

路径评分采用滞回（例如连续 3 个样本、至少 10s 冷却，参数待测），防止抖动；直连失败回退 Relay，网络变化重新收集并允许恢复后升级。用户结束、撤销、认证失败必须停止所有恢复和后台探测。中转控制与直连视频混合时按实际通道显示，不能标记全直连。仅在全部业务迁出后释放 Relay 数据资源；必要信令可保留。

Host 每秒同时读取活动 QUIC 视频路径的 RTT 和累计发送计数，覆盖初始连接和后台恢复的路径。RTT 相对该路径的历史最低值显著上升时，暂停健康窗口累进和码率上调；TCP 回退仍按持续丢包或传输中断触发。重试间隔为 15 秒，首次恢复按协商的启动时机处理。

Windows Viewer 已出画后监听网络地址和可用性变化。通知去抖 500 毫秒后通过原授权控制流发一次心跳。4 秒内未收到对应回执则进入有界重连，保留已验证指纹和授权路径设置。健康控制流收到回执后继续原会话。可用 `--network-change-recovery-lifecycle` 验证探测失败后的 Viewer 重连决策，网卡切换需双机实测。

Android Viewer 出画后也会探测默认网络变化，与 Windows 共用 500 毫秒去抖和 4 秒控制心跳限时。Android 控制写入器按实际发送顺序分配序号，只有匹配的回执可以结束探测。成功时保留原会话，超时或队列阻塞时进入现有有界重连。Android 测试项目覆盖去抖、无关回执、再次换网及超时。Wi-Fi 和移动数据切换仍需真机验证。

自动模式因故障通过 Relay 重连时，可协商 `ice-after-tcp-reconnect-v2`。重连仍先通过 TCP 出画，随后在后台重新收集和提名 UDP 路径。Host 未接受能力时继续用 TCP。显式 TCP 或仅 Relay 的会话不会启用该升级。原生回环验证入口 `--relay-background-ice <Host.dll>` 覆盖 TCP 重连后升级与 UDP 丢失回退。

Windows 和 Android Viewer 可协商 `audio-recovery-v1`。Host 检测到系统音频传输中断后，通过原授权控制流发放短期一次性票据。Viewer 使用固定证书的 TLS 建立独立音频附件，旧的播放实例结束后再启动新实例，并保留静音设置。每个会话最多重接两次，每次最多等待 8 秒。回环验证入口为 `--audio-recovery-tls` 和 `--relay-host <Host.dll>`，覆盖错误证书、票据重放和 Relay 通道隔离。Android 的 AudioTrack 切换需在真机验证。

启用 Android 诊断后，`audio_first_write` 表示 AudioTrack 已接受该音频流的首批样本。用 `correlation_id` 与视频首帧关联，`recovery_attempt=0` 为初始音频流，正值为重接提议序号。静音期间不会写入样本。该记录用于确认应用提交播放的时间点，听感与设备实际输出需另测。

## 8. UI 与安全

Relay 的 `relaxdesk.relay.forwarded_bytes` 按 `channel` 和 `direction` 累加成功转发的字节。方向为 `viewer_to_host` 或 `host_to_viewer`。标签只采用协议中固定的通道和方向值，用于分别观测视频和控制流量。

设备列表显示在线/离线/未知、当前路径（LAN/VPN/IPv6/P2P/Relay/混合）和已测 RTT；编辑页可添加多个手工地址和目录别名、查看已发现地址、设置自动/仅直连/指定路径。无实际探测不显示虚假在线或 RTT。Windows/Android 国际化沿用现有资源。默认不持续高频扫描，后台探测限流，移动端考虑电量。目录和 Relay 继续执行配额、票据绑定、认证、撤销；候选来源不可信，限制长度、数量、TTL、请求频率和允许范围，防止 SSRF、LAN 扫描及反射放大；不记录密码、票据、完整 IP 或设备 ID 到公共指标。不得降低端到端 TLS 固定、首次本机审批及设备证明。

Windows 连接统计和工具栏提示分别列出视频、控制、文件、剪贴板和音频的实际路径。Android HUD 显示视频、控制和正在播放的音频路径。未启用的附件不显示为直连，音频和剪贴板重接成功后按新路径显示。

初始 QUIC 视频回退到 TCP 时，仍承载控制、文件、剪贴板或音频的 QUIC 连接保持打开。`--statistics-contracts <Host.dll> <output> oversized` 使用超大合成帧触发回退，同时验证文件和剪贴板路径仍显示为直连，剪贴板在断开前仍有双向流量。

协商了视频恢复的会话可以在另一条 QUIC 连接上恢复视频。新连接的统计和清理由视频路径独立管理，原连接继续承载已绑定的业务流。`RelaxDesk.Smoke <Host.dll> --quic-retained-recovery` 使用超大合成帧触发回退，再验证视频重新走 QUIC、原 QUIC 音频仍在接收。完整的 `--quic-production` 回归也覆盖这个场景。

Android 设备列表在前台刷新时检查目录设备的主入口及别名。每轮同时最多四个设备探测，每台设备最多三秒。证书或身份不符显示未验证，无法访问目录时显示未知；在线只表示目录报告有效租约且 Host 指纹匹配。离开页面时取消探测。

Android 设备列表在前台监听默认网络变化。切网时取消旧扫描并重新检查设备，退出前台时注销监听。重新扫描沿用原有并发限制。

Android 前台列表也会探测已固定证书指纹的直连地址。在具备本地网络权限时，探测遵循指定地址或备用地址设置，复用 Windows 使用的 Host 状态协议。自动模式的目录设备可并行检查已保存的直连地址和目录入口。最多同时运行四组探测，目录在线和直连可达采用不同标签。

Windows 和 Android 的直连可达状态可附带实测 RTT，计时从固定证书的 TLS 建立后发出状态请求到收到有效响应。目录在线状态和旧版 Host 的兼容响应不显示该数值。Windows 在地址变化或新一轮未测得有效响应时清除旧 RTT。

Windows 设备列表收到系统网络地址或可用性变化通知后，清空上一网络的可达状态和 RTT。旧扫描的结果失效，下次定期扫描重新取样。正在连接或已连接的卡片仍按会话状态显示。

仅 Relay 的设备状态只查询目录入口和别名。目录不可达或超时时显示未知，即使已保存的主直连地址可达也不会显示直连 RTT。收到目录的有效响应且没有在线租约时才可显示离线。Windows 的 `--device-manager-contracts` 覆盖目录不可达及自动模式直连仍可达的场景。

Windows 和 Android 的目录状态检查将 TLS 验证失败、HTTP 401/403 或目录身份不匹配视为未验证，并停止本轮目录别名查询。自动模式仍可通过独立校验的直连探测确认设备在线。

`--loopback-relay` 验证指定地址不可用时不会尝试备用入口。`--relay-host <Host.exe>` 验证目录离线时，初连与仅重连模式都能通过指定地址和固定证书出画并完成控制心跳，文件、剪贴板与音频使用同一选定地址。重连沿用原设备证明。随后验证仅 Relay 重连会忽略已缓存的直连路径。

可用 Windows Viewer 的 `--statistics-contracts <Host.dll> <output>` 验证统计窗口显示活动附件。测试使用合成桌面和 CPU 渲染，Viewer 构建目录需要同架构的 `RelaxDesk.Native.dll`。

## 9. 实施顺序与验收

P0-A：基线日志、双栈 listener、候选分类和网络代次；P0-B：设备记录迁移、目录候选发现、离线直连；P0-C：统一调度及 ICE 生命周期优化；P1-D：路径升级/恢复及可选映射；P2：依据真实失败数据评估额外穿透技术。每阶段独立 PR、测试与回滚开关；先保持协议 v1 兼容或明确协商 v2，不静默改变 wire 格式。优先复用现有依赖，记录包体积和空闲资源差异。

测试入口：RelaxDesk.Tests/Connection/HostListenChecks、ConnectionHistoryChecks、Rendezvous/DeviceRelayChecks、WindowsIceRelayChecks、Android.Tests/ConnectionQrChecks、现有 --relay-host、--relay-host-ice、--quic-streams、--quic-recovery-lifecycle；新增确定性 fake clock/socket 调度、迁移、候选过滤、迟到 ICE、单次审批、取消泄漏、身份替换、票据重放、切换重复输入/文件哈希测试。真实双机矩阵：同 LAN、IPv4-only、IPv6-only、双栈、Tailscale（直连及 DERP）、普通 NAT、双 NAT、CGNAT、严格 NAT、UDP 禁止、跨国高 RTT/丢包、Wi-Fi/移动网络切换、目录不可用、Windows Home/Server、Android ARM64。每场景建议至少 30 次独立连接，记录首帧 p50/p95、直连成功率（分场景和路径）、Relay 字节、升级时间、恢复时间、失败阶段、CPU/内存/句柄及包大小。先测基线再比较；目标为可直连场景成功率改善、首帧不退化、Relay 流量下降、无认证回归、无资源泄漏。无真实数据不宣称成功率提高。

## 10. 参考

- [RFC 8445 ICE](https://www.rfc-editor.org/rfc/rfc8445)
- [RFC 8838 Trickle ICE](https://www.rfc-editor.org/rfc/rfc8838)
- [RFC 8863 ICE PAC](https://www.rfc-editor.org/rfc/rfc8863)
- [RFC 8305 Happy Eyeballs](https://www.rfc-editor.org/rfc/rfc8305)
- [RFC 8489 STUN](https://www.rfc-editor.org/rfc/rfc8489)
- [RFC 6887 PCP](https://www.rfc-editor.org/rfc/rfc6887)

各节记录已实现的行为和可复现的自动化入口。回环结果可用于比较合成场景。真实 NAT、物理网卡切换及设备矩阵的验收仍按第 9 节执行，新增时限和配额以现场测量为后续调整依据。
