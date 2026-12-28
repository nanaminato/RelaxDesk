# QUIC 视频中转与 WSS 回退

基线 main ecab0e37。交付给 Codex 的实现规格。本文只做设计。第一期以 Windows Host、Windows / Android Viewer 和 Linux Rendezvous 为目标。

## 决策与边界

让现有端到端 QUIC 经一个可选的 UDP 转发端口穿过 Relay。两端各自出站，Relay 只转发已配对的加密 UDP 载荷。QUIC 握手、Host 证书固定、媒体票据、拥塞控制仍在两端。避免两段 QUIC 终止、嵌套可靠流和新增服务端 QUIC 运行时。代价是需要 UDP 部署、地址验证、限速和额外包头。仅开放 HTTPS 的部署继续完整工作。

优先保留已成功的局域网、直连和 ICE。首期只升级已建立的 DeviceRelay 视频，控制、键鼠、文件、剪贴板、麦克风继续原通道。音频先保持可靠路径，确保两端不会因视频升级隐式启用 Opus 数据报或可靠流迁移。后续按实测单独评估音频和可丢弃的指针移动。GuestDirect、libjuice 候选排序和既有直连恢复均不改。无需为旧版本增加协议翻译。

| 条件 | 行为 |
| --- | --- |
| Auto 网络 + 自动路由 | 已选中 WSS 中转且直接媒体未成功时才尝试，直连成功不申请额度 |
| Auto + RelayOnly | 允许 QUIC 中转，禁止 ICE 和对端地址探测 |
| Tcp、DirectOnly、未启用、任一端不支持 | 不启动新探测，遵循原路由约束 |
| 显式 Udp | 保留现有强制模式语义，首期不扩展，不能静默改成 TCP |

RelayOnly 的路径限制与 NetworkMode 分开判断。当前 SessionClient.Connect.cs 对 initialIce 的限制保留。不能把 Relay 地址写入 DirectPeerAddress，也不能靠 QuicPort 非零推断为直连。

## 建立顺序

1. 沿用 HTTPS 会话申请、Viewer 准入和 RelayBroker 配对。以 DeviceRelayTransport 最终选中的 origin 和 Control 隧道为准，别名竞速失败者不得创建 UDP 状态。先让 WSS 视频出首帧，备用视频流保持打开。新探测完全异步，不延长登录或首帧截止时间。
2. 服务端开启功能后，在已验证的 Control 两侧 WebSocket 升级响应中分别附加私有授权信息（建议单个受限长度的 base64url 字段）。包含版本、随机 128 位配对 ID、角色、各自独立的 256 位随机密钥、UDP 端口、有效期。仅走外层 TLS，禁止放入 URL、日志或端到端业务包。先验证 Windows 和 Android 能读取升级响应头，代理剥离字段则跳过。Host 的 DeviceRelayHost.Attach 将授权按本地 TCP 连接的完整端点对登记，Host 接受端在确认是对应 Control 后一次领取，连接关闭或超时移除。禁止以设备 ID、最近会话或 IP 单独索引。先用并发测试验证此映射，若无法可靠绑定则停止启用该路径。
3. 两端通过已认证的会话控制协议声明 relay-quic-video-v1 能力，只有各自具备授权和本机 QUIC 支持才声明。Host 在已有恢复调度器中发起一次新类型 offer，带配对 ID、递增代次、全新媒体票据。Viewer 校验同一配对、策略和代次后应答。每代用新 QUIC 端点。消息按现有 Wire 帧约束编码，未知类型不得进入普通 ICE 恢复分支。
4. 两端向各自已验证 Relay 域名的配置端口注册，支持 IPv4 与 IPv6 混合。Host 将收到的载荷送入仅绑定环回的本代 QUIC 监听端点，Viewer 通过本地 UDP 代理调用 ProbeQuicMedia。参考 LibjuiceIceVideoPath.LocalProxy 的收发方式，独立实现转发器，不创建 ICE agent。环回只接受预期源端点，外网套接字只接收目标 Relay。不得使用对端传来的任意目标地址。
5. 双侧注册完成后，执行现有证书验证、QuicDatagramAttachment 和有效载荷预算检查。Viewer 发 ready，Host 在控制流上确认同代切换并发送关键帧。Viewer 收到可解码的新关键帧才提交，回复 active。提交前保持 WSS 可用，短暂重叠时按代次与帧序去重。超时、拒绝或取消均丢弃候选，Host 继续或恢复 WSS 关键帧。禁止两个读取器同时消费 Control。

## UDP 转发协议草案

由 Core 共享编解码，网络字节序。固定头为版本 1 B、类型 1 B、角色 1 B、保留 1 B、配对 ID 16 B、代次 4 B、包序号 8 B，末尾附 16 B 截断 HMAC-SHA256，覆盖方向标记、头和载荷。方向标记区分客户端上行与服务端下行，固定时间校验。每侧只持本侧密钥，Relay 验证后按接收侧密钥重新认证，内部 QUIC 字节不变。每方向独立递增序号和 256 包滑动防重放窗口，认证通过后更新。代次不能回退，序号不回绕。

- REGISTER 携带 16 B 随机数，CHALLENGE 返回等长随机挑战，PROVE 回显。挑战绑定角色、代次、源 IP 和端口，3 秒失效。验证前不得放大响应，未知 ID、错误认证或越限静默丢弃。只为已授权 Control 保存固定大小状态。重复注册幂等，双方已验证后回 READY，可重试查询。DATA 仅在同代双侧 READY 后双向转发，目标仅来自已验证的另一侧。PING/PONG 仅保活，不作为视频健康证据。
- 一个 DATA 对应一个完整 QUIC UDP 包。首个验证点是原生 QUIC 能否限制实际发出的 UDP 载荷。按 IPv6 最小 MTU 1280 扣除 40 + 8 + 48 只剩 1184 B，无法保证 1200 B Initial。**必须先做双向带填充的路径探测**，至少验证外层 UDP 载荷 1248 B，IPv6 对应 MTU 1296。探测回复不大于请求。按两段较小值扣除 48 B 设置原生最大 UDP 包，再用 WaitForBudget 得到应用预算，禁止重复扣减。若原生无法限制环回 MTU、实际超限、发生黑洞或无法验证无分片，退回 WSS。禁止自行拆分 QUIC 包。
- 每个 Control 最多一对活动绑定和一个短期候选。配对授权只在该 Control 生命周期内有效，关闭、撤销、取消、到期即清理。到期前退回 WSS。地址变化不自动改绑，重新申请新代并验证。空闲 10 秒保活，30 秒无认证流量回收绑定。RelayBroker 按会话、账户和全局统计 UDP 与 WSS 总开销，复用现有准入与额度，防止换通道绕过限制。超额按现有策略终止或拒绝，禁止借回退绕开封禁。转发队列按字节和时间双限，拥塞时丢弃过期包，不重传、不无限排队。压测每包认证 CPU 和内存成本。

## 恢复与并发

单一调度器持有媒体切换权。WSS 活动 → 候选探测 → 等待关键帧 → QUIC 中转活动 → WSS 恢复。会话取消优先于所有结果，迟到回调按代次丢弃。直接路径恢复优先，禁止与中转探测并发抢占。首期健康中转期间不周期性切回 P2P，网络变化或故障后重选。

建议初值为注册和 MTU 探测共 2 秒，QUIC 附着沿用 ProbeLimit，提交另限 2 秒。失败退避 5、15、60 秒并加入抖动，每个网络最多连续失败三次，切网重置。凭据或证书错误停止本轮升级并记录原因，不能放宽验证。仅保留已认证的原会话。

复用 AutoFallbackVideoChannel 的反馈与序号保护，结合 Host 发送进度识别单向黑洞。静止桌面无新帧不能判故障。有持续发送而无接收进展时沿用现有媒体超时，任一端可发同代 fallback，幂等恢复 WSS 并请求关键帧，确认旧 QUIC 已失效。沿用现有 5 秒备用帧截止时间，仍失败则交由会话重连。Control 断开不允许 UDP 独立续命。Android 切网时销毁旧 socket、代理、定时器与读任务。

## 实施顺序与验收门槛

1. **可行性验证**。先在 Windows / Android 实测升级头、Host 并发映射、环回 MTU 上限、双向 1200 B Initial 和端到端证书验证。检查原生实际包长，不以应用 datagram 长度代替。失败时保持功能关闭，记录阻塞点。比较现有代理实现，避免复制完整 ICE 状态机。
2. **服务端**。修改 Rendezvous/RelayEndpoints.cs、RelayBroker.cs，新增独立 UDP 服务与协议测试。默认关闭，显式配置绑定与公告端口，例如 48201/udp。更新 docs/guides/RELAY-DOCKER.md 和 Compose，映射 UDP、开放防火墙，HTTPS 代理保留升级响应头。UDP 必须到达持有 Control 的同一实例，普通 HTTP 反代不负责 UDP。关闭时拒绝新授权、通知现有会话回退、释放监听，WSS 不重启。
3. **两端**。Core/Transport/DeviceRelayTransport.cs、Core/Rendezvous/DeviceRelayHost.cs 传递会话级授权。Core/Connection/SessionClient.{Connect,Attachments,Recovery}.cs、Host/Media/VideoHostSession.{Handshake,Attachments,Transport}.cs 扩展恢复与互斥。检查原有 ICE 和直连标志，禁止触发 PrepareRecoveredControlAsync 或文件、音频迁移。复用 RelayVideoBudget 的中转限制与 QuicBitrateController 的拥塞反馈，采用较小上限。Windows 和 Android 共用策略。
4. **可观测性**。分别显示控制路径与视频路径，例如“控制 WSS · 视频 QUIC 中转”，不得记作 P2P。统计尝试、成功、回退原因、探测耗时、包长上限、丢弃、活动绑定、吞吐和队列年龄。指标标签使用有限枚举，不记录密钥、票据或配对 ID。

| 测试 | 必须证明 |
| --- | --- |
| 策略矩阵 | 直连和 ICE 成功不产生中转 UDP，RelayOnly 无对端探测，Tcp 无 UDP，代理去头及单端禁用仍能出首帧 |
| NAT 与 MTU | 双端不同 NAT、IPv4/IPv6 混合、单侧封 UDP、仅小包可达、黑洞、切网均有可预测结果，无分片依赖 |
| 隔离 | 同一设备并发、交叉票据、伪造地址、重放、乱序、过期代次、取消竞态、额度耗尽均不串流、不泄漏 |
| 故障注入 | 探测中取消、提交确认丢失、活动中单向断流、静止桌面、WSS 备用失效。正常回退不重登、不重复输入、不破坏文件传输 |
| 资源 | 1、32、128 会话及反复重连，结束后绑定、代理、租用缓冲区和工作任务归零，关闭功能后仅有 WSS |
| 性能 | 相同录屏、编码器和带宽，强制 WSS 对照 QUIC 中转。两段分别注入 0/1/3/5% 丢包、突发丢包、40/150 ms RTT 和抖动，至少各跑三轮 |

在 RelaxDesk.Tests 增加协议、策略和虚拟时钟测试，在 RelaxDesk.Smoke 增加真实 Relay + 两端测试，复跑现有 WSS、ICE、QUIC 恢复和 Android 回环测试。报告首帧、回退耗时、帧龄 p95/p99、超过 250 ms 的冻结总时长、输入延迟、有效帧率、画质、总字节与 Relay CPU。跨机帧龄需校时或用同机采集。建议启用门槛为代表性弱网下冻结总时长中位数下降至少 20%，同画质无损网络首帧与输入 p95 回退不超过 5%，正常 WSS 备用下从触发回退到可解码帧不超过 5 秒。未达到时保持默认关闭并交付实测数据。以上均为待验证目标。
