# RelaxDesk 连接路径优化实施设计

桌面 Viewer 和 Android 已实现 P0。见[对照测量、验收范围与 P1 评估](../benchmarks/CONNECTION-PATH-RESULTS.md)。沿用地址族策略、授权查询和现有 Relay 传输抽象。范围外包括 mDNS、广播、组播、子网扫描、修改 libjuice 和 Relay 转发协议。

## 优化前的行为与复现假设

在 src/RelaxDesk.Core 下，Connection/SessionClient.Connect.cs 的 RaceDirectControlCandidatesAsync 先等待 PinnedControlCandidates.Probe 返回空，再调用 ApprovedCandidateQuery.Fetch。Transport 下的探测预算为 900 ms，目录查询自身上限为 3 s。ControlPathRace 在直连未完成时等待 550 ms 启动 Relay，Relay 成功后给直连 40 ms，选定后取消败方。直连提前返回空时可立即启动 Relay。

用假时钟模拟旧 IP 静默丢包，Relay 在第 620 ms 就绪，第 660 ms 可能取消尚未开始的实时查询。该时序解释一种可能性，实际设备需由诊断确认。控制通道建立经 Relay 也不能推断视频正在中转。

## P0.1 补齐选路日志

复用 ConnectionStepChanged、correlation_id 和两端已有日志。按连接尝试记录单调耗时、首次或重连、用户偏好与实际模式、查询是否启动及跳过原因、探测来源和结果、Relay 就绪时刻、选路终态与原因。区分竞速取消、超时、指纹拒绝和网络代次失效。无法区分限流与拒绝时记 rate_limited_or_denied。

协商后记录恢复能力和未启用原因。复用 ReadSessionPaths() 观察当前路径、ReadConfirmedPaths() 确认首帧及变更，分开记录控制和视频。未确认时保留未知，不能用控制通道或 UDP 标签推断视频直连。沿用现有恢复事件，不新增路径模型、轮询或 UI。日志不输出地址、身份、指纹、票据或密钥。

## P0.2 在 OpenDirect 内延迟并行查询

保持 ControlPathRace 的 550/40 ms、每次 Probe 的 900 ms 和 Fetch 的 3 s 上限。Fetch 会另开 Relay 控制连接并完成 TLS 和设备验证，HostAdmission 也有限流。热缓存命中时应避免这笔开销。

1. 立即用 PinnedControlCandidates.Probe 探测缓存和配置地址。符合授权条件且无已知地址时立即 Fetch。有已知地址则在 100 ms 或首批无有效结果时启动一次 Fetch，取较早者。成功或被取消时撤销尚未启动的查询。100 ms 为初始实验值。
2. 保留 DirectTcpCandidates.IsAdvertisable、地址族和代次检查。实时地址直接交给第二个 Probe。各批沿用内部 Distinct 和数量上限，允许相同端点在两批各拨一次。取消跨批去重，不跟踪 DNS 展开、排队和已拨集合。两批各最多 4 个并行端点任务，合计最多 8 个，底层地址族竞速可使用更多套接字。
3. 用一个异步协调流程串行消费两批的完成结果。延迟到期和首批结束只能触发同一次查询。Task.WhenAny 只用于唤醒，取出并观察完成任务后再判断。两批对 ControlPathRace 仍表现为一个任务。只有已通过指定指纹校验且代次有效的流能胜出。两者同时成功时任选一个，无需追加等待。

```mermaid
sequenceDiagram
    participant C as ControlPathRace
    participant OD as OpenDirect (局部取消源)
    participant P1 as 首批 Probe (缓存/配置地址, <=4 路)
    participant Q as ApprovedCandidateQuery.Fetch (上限 3s)
    participant P2 as 次批 Probe (实时地址, <=4 路)
    participant R as Relay 通道

    C->>OD: 启动直连竞速 (单批预算 900ms, 底层 RaceFamilies 竞速 IPv4/IPv6)
    OD->>P1: 立即并行探测已知地址 (无已知地址则直接跳至 Fetch)
    alt 首批 100ms 内完成且校验指纹/代次通过
        P1-->>OD: 返回可信直连流
        OD-->>C: 交付直连胜方，撤销未启动的 Fetch 与 Relay
    else 满 100ms 或首批返回空/失败 (取较早者)
        OD->>Q: 触发一次实时目录查询 (最多 1 次)
        Q-->>OD: 返回 Host 实时候选地址
        OD->>P2: 启动第二批并行探测 (与未结束的 P1 并行，合计 <=8 路)
    end
    Note over C,R: 若第 550ms 直连仍未完成 (或提前返空)，ControlPathRace 启动 Relay
    C->>R: 并行建立 Relay 控制通道
    alt 直连任一批率先胜出
        OD-->>C: 交付胜方流并释放同批/另一批败方流
        C->>R: 取消 Relay 并释放未交付连接
    else Relay 先就绪
        R-->>C: Relay 就绪，再给直连 40ms 宽限
        Note over C,OD: 40ms 内无直连胜出则取消 OD，等待其清理完毕后交付 Relay
    end
```

### 竞态、超时和所有权

- 单批返回空、普通网络错误或查询拒绝不终止另一批。区分 Fetch 的现有拒绝处理与 Probe 报告的端点指纹错误。暂存已观察到的端点认证错误，按既有规则清理相关缓存，允许另一批以同一预期指纹成功。若没有可信直连，向外层保留已观察到的认证错误，不能用败方取消覆盖它。用户或会话取消优先。沿用 ControlPathRace 的认证异常策略，无需等待已取消的拨号再做身份判定。
- OpenDirect 用一个关联外层令牌的局部取消源停止延迟、查询和两批探测。复用现有超时，禁止为第二批重启 Relay 计时或叠加总超时。网络代次变化只淘汰依赖旧代的来源，保留独立配置地址的现有资格检查。
- 用 try/finally 取消并观察每个已启动任务，释放未选中的成功结果，包括取消后才返回的流。取消本身不会释放已经返回的连接。清理完成后再次检查取消和资格，只有正常交付才能转移所有权。异常或取消退出时释放暂存胜方。查询密钥由查询作用域释放，不遗留无人观察的任务。
- ControlPathRace 会等待 OpenDirect 清理。若首帧延迟被拉长，逐段检查 DNS、TCP、TLS、查询授权的令牌传递，修复具体阻塞点，禁止用丢弃任务规避等待。

| 资源 | 唯一清理责任方 |
|---|---|
| 批内未交付的连接 | PinnedControlCandidates.Probe |
| 两批返回但未向外交付的流 | OpenDirect |
| 直连和 Relay 竞速未交付的流 | ControlPathRace |
| 外层返回后、RetainStream 前失效的流 | RaceDirectControlCandidatesAsync |
| 已接管的正式连接 | SessionClient |

仅胜方进入正式握手，批准后才写缓存。保留 SessionClient.Attachments.cs 现有批准后候选和 ICE 探测。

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

### 视频恢复和控制恢复分别协商

1. 桌面与 Android 在本地分别计算 canStartQuic 和 canRecoverQuic。后者用于原始 Auto 因故临时回退 TCP 的恢复资格，不受初始 UDP 开关误伤。保留用户明确 TCP、平台能力、登录身份、访客及测试模式限制。不要直接放宽 canOfferUdp 来启用整个初始协商。
2. 自动 TCP 重连仍先建立 TCP。发给 Host 的 hello.Network 与 hello.IceVideo 均为空，ReconnectOnly 为真。按实际路径仅提供适用的恢复标志。检查 VideoHostSession.Handshake.cs 的批准结果。视频恢复依赖数据报，不能要求可靠流。以确认的视频帧判断是否切换成功。
3. 桌面 RequestQuicControl 当前依赖 canOfferUdp，临时 TCP 会令其为假。允许初始或恢复具备资格时提供控制能力，同时保留 RequestControlFallback、用户名、可靠流支持与已有测试限制。Android 同步核对 ReliableStreamsAvailable。Core 继续用 requestRecoveredQuicControl 决定是否发送 ControlCapability。重连场景仅对既有 Direct QUIC 控制恢复路径启用，不给 ICE 或 Relay QUIC 强加控制迁移。
4. Host 批准控制能力后复用 SessionClient.Recovery.cs 的绑定、暂存与双方提交。提交前控制留在 TCP。可靠流不可用、Host 未批准或可恢复的绑定超时时，视频可独立恢复，输入继续走 TCP，不能重复发送。身份校验失败保留现有认证策略。文件、音频、剪贴板不随控制开关联动。分别记录视频和控制最终路径。

## P1 复用 Host 恢复机制

先验证 Host/Media/VideoHostSession.Transport.cs 的 WatchQuicRecoveryAsync 从首帧门槛、能力标志、网络变化到发出 offer 的全过程，再跟踪 SessionClient.Recovery.cs 的 ProbeQuicRecovery、双方提交和首个确认帧。逐项定位未协商、未调度、探测失败或未提交。已有流程通过时只补测试与诊断。

保留 Host 对 ICE、Direct QUIC 和 Relay QUIC 的调度、冷却、取消及防重叠逻辑。Relay QUIC 仍是中转，只有确认对端直连才记升级成功。沿用现有通道提交与备用流生命周期，不强制迁移控制、文件或音频。Viewer 不新增定时器、后台 Fetch、网络监听器或迁移状态机。

**暂缓稳定 Relay QUIC 主动升级到 P2P。** WatchQuicRecoveryAsync 在当前恢复路径存活时等待，Viewer 的 _recoveredVideoPath 也只有一个槽位。ICE 重试间隔不代表运行中会周期性重新选路。保留现有路径失效后的恢复和正常重连，不中断健康中转、不并行暂存第二条路径、不新增协议。此场景不以主动切到 P2P 为验收条件。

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

### 必测竞态和恢复回归

用可控完成源同步释放各分支，覆盖相反完成顺序。为每条测试流记录接管和释放次数。假时钟验证调度，真机记录取消至返回的实际耗时。

| 编号 | 注入条件 | 断言 |
|---|---|---|
| R01 | 首批结束与 100 ms 同刻，两批返回同一端点的不同成功流 | Fetch 一次，允许重复拨号，只交付一条流，败方释放 |
| R02 | 两批和 Relay 同时成功，或败方取消后才返回成功 | 仅一次正式握手，其余流各释放一次 |
| R03 | 首批报告指纹错误，次批分别成功、失败、因 Relay 胜出被取消 | 只接受可信地址，无可信结果时已观察的拒绝不丢失 |
| R04 | 查询停在 TLS 或设备验证，仅响应取消，Relay 第 600 ms 就绪 | 第 640 ms 发出取消，响应后即完成，无需推进到 900 ms 或 3 s |
| R05 | 胜方选定后交付前用户取消，另测切网 | 用户取消时全部释放，切网时旧代不提交 |
| R06 | 连续 100 次建连、取消、重连 | 静置后未完成任务和活动测试流回到基线，无未观察异常，实测套接字无持续增长 |
| R07 | Relay ID 临时 TCP，最终直连，只有数据报能力 | TCP 握手不提前启动 QUIC，确认视频转 Direct QUIC，控制仍为 TCP |
| R08 | 桌面与 Android 支持可靠流且双方批准直接控制恢复 | 验证 ControlCapability、绑定、提交和最终控制路径，输入只执行一次 |
| R09 | Host 不批准控制或注入可恢复绑定超时 | 视频仍可转 QUIC，控制 TCP 持续可用 |
| R10 | 用户明确 TCP，与原 Auto 临时 TCP 对照 | 前者无恢复提议，后者按最终路径协商，ICE 分支不误发直接控制恢复 |
| R11 | Host 锁屏限制恢复或拒绝恢复能力 | 已获准的 TCP 会话保持可用，无重复授权 |
| R12 | Relay QUIC 稳定运行超过 ICE 重试间隔 | 仍如实报告中转，无重叠探测或强制断流，失效后沿用原恢复流程 |

按日志、并行查询、重连与 QUIC 恢复分提交。对照 main 测冷启动、热缓存、旧 IP、仅 Relay 和 TCP 重连，报告样本数、查询次数、控制与视频中转比例、首帧 p50/p95、恢复成功数及失败原因。区分自动化、真机和未测项。P1 单独报告。
