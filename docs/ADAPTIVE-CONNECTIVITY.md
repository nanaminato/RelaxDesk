# Adaptive Connectivity / 自适应连接架构

状态：设计提案，非已实现功能。审查基线 main 19b0ad34a3445ba9e1e45b6664073b3cd3464200。补充 [P2P-RELAY-DESIGN](P2P-RELAY-DESIGN.md)，不替换现有安全及媒体协议。

## 1. 基线与问题

- Core/Connection/HostListenAddress.cs 已解析 0.0.0.0 与 ::；Core/Transport/DirectTcpCandidates.cs 已按 dualMode 收集活动网卡地址。不能据此断言所有 Host 入口均默认双栈，实施前检查实际 TCP、QUIC、服务启动参数和防火墙。
- DirectTcpCandidates.Send/Receive 使用 direct-tcp-candidates-v1，最多八个地址，映射候选最多四个，排除 IPv6 link-local；Probe 并行 TLS 固定证书探测，900ms 总预算、40ms 排名窗口，PreferTcp 使用 TCP 建连耗时与 QUIC RTT 比较（两者并非等价测量）。
- Windows/Connection/SavedComputerStore.cs 的 SavedComputer.Validate 强制 Endpoint 与 Relay 二选一，TrustKey 也按入口区分；格式 1 有原子写入、备份和大小限制。Android/Storage/ConnectionStore.cs 需同步审查迁移，不能假定其格式相同。
- Core/Transport/LibjuiceIceVideoPath.cs 已使用 libjuice 公网 UDP socket 和 loopback MsQuic 桥，保留 NAT 映射；不另造 ICE。现有设计文档记录 650ms STUN 初始等待、1s 收集、3s 提名、3s QUIC 绑定，STUN 可配置；实际失败原因需要日志及跨 NAT 实测，不能归咎于某一参数。
- 现有设备 ID 先经 TLS 控制完成审批，再交换 ICE 与 TCP 候选；支持直连 TCP 视频、ICE QUIC 视频及部分可靠流，Relay 视频回退和 reconnect-only TCP 恢复。已有 UPnP 映射只读查询。现有 Android 网络变化恢复优先 Relay。不得将已有能力重复实现。

## 2. 产品目标

一个设备一张卡片，手工 IP/域名、LAN、Tailscale/ZeroTier、全球可达 IPv6、映射 IPv4、ICE UDP 和 Relay ID 可并存。Relay ID 是发现入口，不意味着数据必须中转。默认自动、可禁止 Relay、强制指定路径；保留无服务器的离线直连。无需集成 VPN 客户端，不引入账号系统，不改变桌面授权/UAC。Windows 与 Android 共用选路策略，平台层负责网络事件。

## 3. 设备记录与信任

建议 Core 定义 DeviceProfile、EndpointCandidate、PathObservation（命名可调整）。本地 profile GUID 与已验证 Host 身份分离；以现有 Host 指纹/设备密钥证明绑定身份，目录别名由 origin + server UUID + device ID 组成。地址只是提示，不是信任依据。候选包含地址/端口/协议、来源、网络范围、发现时间、过期时间、网络代次；历史成功路径保存有限的 RTT、失败分类及时间，不持久化 ICE 密码、票据或临时映射。手工地址与动态地址分开，动态地址过期不删除手工配置。不同 Host 指纹绝不自动合并，证书变更必须走明确的重新信任流程。

Windows 格式 2 原子迁移格式 1：保留 GUID、名称、用户名、凭据引用、收藏、缩略图、偏好、目录及备份；原 direct/relay 各成为一个入口，不能凭相同 IP/名称合并。审查 DeviceTrustStore、ConnectionHistory、ViewerCredentials、ComputerConnectionUi、Android ConnectionStore；将凭据与已验证设备关联，未经验证的候选不发送密码。迁移失败保留原文件，测试重复迁移、删除备份、损坏恢复及旧信任键映射。

## 4. 双栈与候选发现（P0）

默认自动监听 IPv4+IPv6，优先验证 IPv6Any DualMode 的实际行为，平台不支持时独立 IPv4/IPv6 listener；避免重复绑定和端口不一致。保留用户指定单地址/接口的限制，QUIC 与 TCP 分别验证，不自动扩大防火墙权限。IPv6 不可用时 IPv4 正常工作。正确处理 IPv4-mapped、IPv6 scope、临时地址、ULA、VPN 路由；link-local 仅本链路且使用本机 scope，不跨目录发布。排除 wildcard、loopback（测试除外）、multicast、无效端口。不能仅凭 100.64/10 判断 Tailscale，结合接口及实际路由；无需调用 Tailscale API。

网络地址/可用性变化去抖约 300–1000ms，生成新 network generation，撤销旧动态候选并重新收集；Android 复用 AndroidDefaultNetworkWatch，Windows 使用 NetworkChange。限制候选总量（初始 16，按地址族/来源保留配额），按实际路由、网络匹配、近期成功和地址有效期排序。LAN 可用经认证的局部发现或缓存；禁止广播凭据和稳定身份秘密。目录只向获准连接的 Viewer 提供短期候选，不公开私网拓扑。首次未信任连接仍走现有审批；已信任设备可经受控目录挑战获取绑定身份、nonce、有效期的候选，或直接使用本地缓存；候选交换与审批不能互相绕过。目录不主动拨号客户端地址。

## 5. 统一连接调度（P0）

建议 Core/Transport 下 ConnectionOrchestrator、CandidateGatherer、PathMonitor，复用 DirectTcpCandidates、DeviceRelayTransport、SessionClient、ConnectionRecovery、ICE/QUIC 附件；不让 UI 或媒体直接选路。状态 Discover -> Probe -> Verify -> Admit -> Active -> Recover/Upgrade -> Closed。并行探测不等于并行登录：先验证 Host 证书及路径可用性，单一赢家提交密码/设备证明/审批，输家取消并释放 socket、票据和容量。Relay 信令与数据路径分开。

初始可调策略：历史可达路径、LAN、VPN 立即探测；IPv6/IPv4 交错约 150–250ms，ICE 同步启动（获准交换后）；Relay 信令立即启动，约 500–1000ms 可启用数据兜底，不等所有直连失败。TCP 探测预算按历史 RTT 调整，初始 0.9–3s，后台有界继续。每设备并发拨号初始 4–8，整体限制并发及总时限。首个安全可用路径建立会话，近同时成功时优先稳定直连；以同类应用层 RTT、丢包、抖动、可用带宽、历史成功率及中转成本评分，不直接比较 TCP connect 时间与 QUIC RTT。无样本不假装精确。强制路径不静默回退，禁止 Relay 不发送中转业务数据。身份不符立即拒绝，认证拒绝不重试其他入口绕过。

## 6. 提高打洞成功率（P0/P1）

先加阶段诊断：native load、STUN DNS/可达性、host/srflx/prflx 候选数、地址族、ICE nomination、QUIC TLS/bind、Relay fallback。区分无 STUN 配置、无反射候选、UDP 被阻、超时、身份拒绝；不要从一次失败推断 NAT 类型。检查双方安装包是否实际包含并加载匹配 ABI 的 libjuice/MsQuic。

复用 libjuice 同一公网 socket 做 STUN、检查、数据；双端同时准备，通过已认证控制信令交换 ICE credentials、generation 和 ready，处理重复/乱序及取消。审查固定版本 API 对 trickle ICE、候选回调、end-of-candidates、peer-reflexive、ICE restart、PAC 的支持；若不支持，先使用有界完整收集/重试或评估升级，不虚构 API，不自写不完整 ICE。将前台快速回退与后台 ICE 生命周期分离：Relay 已出画仍允许探测，后台预算初始 40s（依据 RFC 8863 默认事务超时 39.5s，按实现与实测调整），成功即结束，网络变化或用户取消立即释放。避免在所有当前候选失败时过早终止。保持活跃 NAT 映射，初始空闲 keepalive 15–25s 加抖动，按库行为与实测调整，避免重复心跳。

STUN 支持自建/配置多个可信节点，检查 IPv4/IPv6 可达性；如果库每 agent 仅支持单 STUN，使用有界备用轮次，不把不同 socket 的映射当成同一候选。多 STUN 不是严格 NAT 的万能解法。公网 IPv6 优先探测但仍受防火墙限制。P1 可选 UPnP/NAT-PMP/PCP 自动映射：默认关闭，明确用户授权，最小端口、短租期、续租及退出清理，仅操作自身创建的映射，保留现有只读发现。P2 评估 TCP simultaneous-open；端口预测不作为默认策略，不扫描端口。双方严格 NAT 或 UDP 被封时保证 Relay 可用，不承诺 100% P2P。

## 7. Relay 到直连升级与恢复（P1）

先完成 P0 的新连接选路，再做活跃会话迁移。会话身份独立于 transport；复用现有 reconnect-only、QUIC 可靠流、附件票据及视频回退机制。设计版本化 path-offer/accept/commit/abort，绑定 session ID、双方身份、generation、短期一次性票据；新路径完成 TLS 和业务通道验证后才提交，旧路径保持至双方确认。每代只有一个有效控制写入者，禁止重复输入；切换释放按键/鼠标状态或按现有清理规则重建，视频丢弃旧代队列并请求关键帧，音频/剪贴板去重，文件用已有续传票据和偏移校验。不能安全迁移的通道先保留原路径，或明确有界重连，不宣称无感。

路径评分采用滞回（例如连续 3 个样本、至少 10s 冷却，参数待测），防止抖动；直连失败回退 Relay，网络变化重新收集并允许恢复后升级。用户结束、撤销、认证失败必须停止所有恢复和后台探测。中转控制与直连视频混合时按实际通道显示，不能标记全直连。仅在全部业务迁出后释放 Relay 数据资源；必要信令可保留。

## 8. UI 与安全

设备列表显示在线/离线/未知、当前路径（LAN/VPN/IPv6/P2P/Relay/混合）和已测 RTT；编辑页可添加多个手工地址和目录别名、查看已发现地址、设置自动/仅直连/指定路径。无实际探测不显示虚假在线或 RTT。Windows/Android 国际化沿用现有资源。默认不持续高频扫描，后台探测限流，移动端考虑电量。目录和 Relay 继续执行配额、票据绑定、认证、撤销；候选来源不可信，限制长度、数量、TTL、请求频率和允许范围，防止 SSRF、LAN 扫描及反射放大；不记录密码、票据、完整 IP 或设备 ID 到公共指标。不得降低端到端 TLS 固定、首次本机审批及设备证明。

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

本提案基于静态代码及现有设计文档审查，未运行构建、真实 NAT 或设备测试。所有新增时限、配额、命名为实施起点而非测量结论。
