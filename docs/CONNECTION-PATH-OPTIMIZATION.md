# RelaxDesk 连接路径优化实施设计

适用于桌面 Viewer 和 Android。先完成 P0 并提交测量结果，再分别评估两个 P1。仅设计，未改变运行行为。无需等待 #30 或 #31 合并。沿用地址族策略、授权查询和现有 Relay 传输抽象。范围外包括 mDNS、广播、组播、子网扫描、修改 libjuice 和 Relay 转发协议。

## 现状与复现假设

在 src/RelaxDesk.Core 下，Connection/SessionClient.Connect.cs 的 RaceDirectControlCandidatesAsync 先等待 PinnedControlCandidates.Probe 返回空，再调用 ApprovedCandidateQuery.Fetch。Transport 下的探测预算为 900 ms，目录查询自身上限为 3 s。ControlPathRace 在直连未完成时等待 550 ms 启动 Relay，Relay 成功后给直连 40 ms，选定后取消败方。直连提前返回空时可立即启动 Relay。

用假时钟模拟旧 IP 静默丢包，Relay 在第 620 ms 就绪，第 660 ms 可能取消尚未开始的实时查询。该时序解释一种可能性，实际设备需由诊断确认。控制通道建立经 Relay 也不能推断视频正在中转。

## P0.1 补齐选路日志

复用 ConnectionStepChanged、correlation_id 和两端已有日志。按连接尝试记录单调耗时、首次或重连、用户偏好与实际模式、查询是否启动及跳过原因、探测来源和结果、Relay 就绪时刻、选路终态与原因。区分竞速取消、超时、指纹拒绝和网络代次失效。无法区分限流与拒绝时记 rate_limited_or_denied。

协商后记录恢复能力和未启用原因。复用 ReadSessionPaths() 观察当前路径、ReadConfirmedPaths() 确认首帧及变更，分开记录控制和视频。未确认时保留未知，不能用控制通道或 UDP 标签推断视频直连。沿用现有恢复事件，不新增路径模型、轮询或 UI。日志不输出地址、身份、指纹、票据或密钥。

## P0.2 在 OpenDirect 内延迟并行查询

保持 ControlPathRace 的 550/40 ms、每次 Probe 的 900 ms 和 Fetch 的 3 s 上限。Fetch 会另开 Relay 控制连接并完成 TLS 和设备验证，HostAdmission 也有限流。热缓存命中时应避免这笔开销。

1. 立即用 PinnedControlCandidates.Probe 探测缓存和配置地址。符合授权条件且无已知地址时立即 Fetch。有已知地址则在 100 ms 或首批无有效结果时启动一次 Fetch，取较早者。成功或被取消时撤销尚未启动的查询。100 ms 为初始实验值。
2. 过滤不可发布地址，按规范化字面 IP、IPv6 scope 和端口去重。仅排除确定已尝试或仍在探测的有效重复项，避免把排队、截断或失效的缓存项当成已探测。无法确定时允许重复。无需跨批 DNS 去重、共享队列或新调度器。
3. 新地址立即交给第二个 Probe。复用各自的地址族竞速、指纹校验和取消逻辑。两批各最多 4 个并行端点任务，合计最多 8 个，底层地址族竞速可能使用更多套接字。两批对外仍是一个直连任务。
4. 取首个已验证且代次有效的成功流。单批返回空、普通失败或查询被拒不能抢先结束另一批。旧地址指纹不符时保留拒绝并按现有语义清理缓存，另一批可用同一预期指纹验证新地址。无有效胜者时保留认证失败，不能把已知拒绝吞成普通超时或静默降级。外部取消优先。
5. 选定后取消并观察败方、释放迟到流和查询密钥。保留提交前代次复核和批准后写缓存逻辑。仅胜方进入正式握手。确认取消清理不会等待完整查询期限。沿用 SessionClient.Attachments.cs 批准后下发的 DirectTcpCandidates 与 ICE 探测，不追加查询。

## P0.3 自动 TCP 重连与 QUIC 恢复必须一起修复

在 SessionClient.Connect.cs 收窄 relayOnlyRecovery 和 queryTarget 对自动重连的限制。Automatic 经设备目录重连时允许先竞速可信直连 TCP，继续使用原恢复凭据。实时查询仍要求允许本地候选、已授权设备、有效设备密钥、目录目标与预期指纹匹配等条件。不得全局删除 reconnectOnly 或放开首次媒体协商。保留 RelayOnly、DirectOnly、RequiredDirectEndpoint、访客限制和 ResumeSignInGrant 的路径约束。票据限制换路时保留原路径，不另开登录。

### 修复原始目标与实际路径不一致

Relay ID 入口即使直连胜出，原 relay 对象仍可能存在。此时 ActiveTransport 已切到 DirectTcpSessionTransport，ICE 恢复条件不成立。如果客户端也按 relay is null 禁用直接恢复，两条恢复路径都会落空。

- 桌面 ViewerWindow.SessionSetup.cs 检查 RecoverDirectQuicAfterTcpReconnect、RecoverIceAfterTcpReconnect 和 ConnectQuic。Android RemoteDesktopSession.Connect.cs 同步检查 recoverDirectQuic、datagrams、ConnectQuic 和恢复 ICE 工厂。用原始自动模式、临时 TCP 回退、平台能力和用户授权决定可提供哪些能力，移除仅因存在 relay 对象而关闭直接恢复的条件。复用已有标志，无需新增协议字段。
- Core 在控制选路完成后复用 requestDirectAfterTcpReconnect 和 requestIceAfterTcpReconnect。按下表选择，保留 RequestQuicRecovery、用户身份、Host 协商与现有控制通道能力约束。核对 DirectControlEndpoint 及实际对端地址，禁止复用败方的 Relay 授权。

| 实际状态 | 应有行为 |
|---|---|
| 自动回退 TCP，直连胜出且对端地址有效 | 满足能力时提供 DirectAfterTcpReconnectCapability，不提供 ICE 重连能力 |
| 自动回退 TCP，Relay 胜出 | 满足条件时提供 IceAfterTcpReconnectCapability，保留独立的 Relay Recovery 条件 |
| 用户明确指定 TCP、平台无 QUIC 或 Host 不支持 | 保持 TCP，不强制升级，不循环重连 |
| 恢复被拒或探测失败 | 保持当前可用通道，由原恢复机制处理后续尝试 |

## P1 复用 Host 恢复机制

先验证 Host/Media/VideoHostSession.Transport.cs 的 WatchQuicRecoveryAsync 从首帧门槛、能力标志、网络变化到发出 offer 的全过程，再跟踪 SessionClient.Recovery.cs 的 ProbeQuicRecovery、双方提交和首个确认帧。逐项定位未协商、未调度、探测失败或未提交。已有流程通过时只补测试与诊断。

保留 Host 对 ICE、Direct QUIC 和 Relay QUIC 的调度、冷却、取消及防重叠逻辑。Relay QUIC 仍是中转，只有确认对端直连才记升级成功。沿用现有通道提交与备用流生命周期，不强制迁移控制、文件或音频。Viewer 不新增定时器、后台 Fetch、网络监听器或迁移状态机。

**暂缓纯 TCP 会话从 Relay TCP 中途切到 Direct TCP。** 保留初始直连 TCP 视频成功时的 DirectControlMigration，不扩展晚绑定或复用旧票据。UDP 不可用时允许继续中转，在下一次正常重连重新选路。

若日志证实同网段地址经常排在首批并发槽之后，再按当前网络近期成功、接口同前缀、其余地址做简单优先排序。尊重地址族限制及偏好，不写死 /24，不屏蔽 VPN 或虚拟网卡，不增加评分系统。

## Codex 验收与交付

扩展 Transport/LoopbackRelayChecks、Rendezvous/DeviceRelayChecks 和 RealHostScenarios。竞速用可控时钟，恢复使用真实 Host。桌面和 Android 都要覆盖 Relay ID 入口，分别记录能力提议、Host 批准、恢复提交和确认路径，不能只断言 TCP 重连成功。

| 用例 | 通过条件 |
|---|---|
| 缓存 20 ms 命中、无缓存、首批 30 ms 全部失败 | 分别为零查询、立即查询、约 30 ms 查询，每次尝试最多一次 |
| 旧 IP 挂起 900 ms，查询耗时 100 ms，新地址验证 30 ms | 第 100 ms 查询，约 230 ms 直连，取消旧探测，正式 Relay 未启动 |
| 查询挂起或被限流、重复地址、两批同时成功 | 已知地址仍能胜出，仅一条流进入正式握手，无迟到流泄漏 |
| 旧 IP 为另一 Host、新地址正确或全部指纹错误 | 前者只接受可信新地址，后者保留认证失败 |
| Relay ID 自动 TCP 重连，原 relay 非空，局域网可达，双方支持 QUIC | Direct TCP 胜出，协商直接恢复，收到 Host offer，确认视频切至对端 QUIC，无第二次登录 |
| 同一入口直连 TCP 不可达，随后 ICE 恢复可用 | 经 Relay TCP 恢复，协商 ICE，确认视频转为 P2P。仅切至 Relay QUIC 不算通过 |
| 明确 TCP、无 QUIC、Host 拒绝、UDP 持续不可达 | 分别验证禁用或失败后 TCP 可用，无新增重连或纯 TCP 迁移 |
| 强制路径、登录交接、访客、缺密钥、地址族限制 | 不越权查询或改道，不重复审批或消费票据 |
| 切网、取消、连续重连、恢复期间传文件 | 旧代不提交，无重复恢复循环、重复输入、共享流误关或缓存污染 |

按日志、并行查询、重连与 QUIC 恢复分提交。对照 main 测冷启动、热缓存、旧 IP、仅 Relay 和 TCP 重连，报告样本数、查询次数、控制与视频中转比例、首帧 p50/p95、恢复成功数及失败原因。区分自动化、真机和未测项。P1 单独报告。
