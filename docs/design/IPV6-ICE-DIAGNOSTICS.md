# Relay ID 会话的 IPv6 直连、ICE 打洞与路径诊断

> [实现与验收记录](../acceptance/RELAY-QUIC-AND-ICE.md)列出了已运行的测试、部署边界与待验证项。下文保留原设计和目标。

状态为待实现。本文补充 [自适应连接设计](ADAPTIVE-CONNECTIVITY.md)，面向 Windows Host、Windows Viewer 和 Android Viewer。目标是在双端 IPv6 可达时减少视频中转，同时保持 IPv4 成功率、首帧速度和弱网连续性。当前没有跨运营商成功率基线。

**破坏性升级。** Host、Windows Viewer 和 Android Viewer 同步升级，统一使用新版会话协议与指定补丁库。删除地址策略的可选能力探测、双协议分支、历史配置迁移和跨版本互通测试。Relay 保持现有转发协议，无需解析地址策略。保留 IPv4、双栈和纯 IPv4 Relay。协议或安装包错误必须明确失败，只有路径不可用时才按用户设置回退。

**Codex 实施顺序**：先做第 3.2 节的双端候选对排序实验，提交基线、结果和取舍；再完成同一个补丁中的严格过滤、统一握手与恢复；最后接入诊断、TCP 排名和双端 UI。排序方案尚未验证。先用原生测试驱动两个 agent，无需等 UI 完成。

## 1. 先确认现有边界

| 代码入口（相对 src） | 已有行为 | 本次工作 |
| --- | --- | --- |
| RelaxDesk.Core/Transport/DirectTcpCandidates.cs | 枚举、过滤、验证 TCP 候选 | 检查截断前双栈覆盖，记录获选端点族 |
| RelaxDesk.Core/Transport/IceVideoProtocol.cs | 按地址族和 host/srflx 分组轮取，支持 ice-refresh-v2，已有 ice_gather 和 ice_nomination | 保持 24 条和小于 4096 ASCII 字节的限制，区分本地、远端、实际候选对 |
| RelaxDesk.Core/Transport/LibjuiceIceVideoPath.cs | libjuice 收集和检查，QUIC 通过本地 UDP 桥转发 | 读取获选远端候选，核查双栈构建和真机表现 |
| RelaxDesk.Core/Connection/SessionClient.Attachments.cs | 收到候选后启动 TCP 探测，与 ICE 交换重叠，QUIC 建立后取消 TCP 探测 | 补齐 Viewer 诊断回调，跟踪初始绑定、回退与恢复 |

Relay ID 是发现入口。控制、视频、文件可能走不同路径。以实际承载视频的传输为主要指标。全球 IPv6 可减少 NAT 障碍，仍受路由、状态防火墙和 UDP 策略影响。IPv6 host 对可直接完成连通性检查，不能要求必须出现 IPv6 srflx。仅有 ULA 也不能推断公网可达。

## 2. 路径证据与诊断

复用现有会话状态与日志。ICE 完成提名后，用 [juice_get_selected_candidates](https://github.com/paullouisageneau/libjuice/blob/v1.7.6/src/juice.c#L107-L123) 查询远端，传入 (agent, NULL, 0, remote, sizeof(remote))。在现有 C# 包装中绑定该上游接口，检查返回值、有界缓冲区和解析结果。[上游实现](https://github.com/paullouisageneau/libjuice/blob/v1.7.6/src/agent.c#L768-L785) 可能以首个本地候选填补缺失记录，故不报告本地候选类型或地址族。地址族仅表示本机观察到的对端。查询失败显示 unknown，不猜测，不影响正常媒体。原生状态回调只发通知，退出回调后持有效句柄读取。

提名记录 ice_selected，QUIC 身份校验及绑定通过、Viewer 收到该路径首个有效帧后才更新 video_path。TCP 取实际承载视频的已验证连接。恢复、回退和断开时更新或清空当前值，用现有 generation/attempt 排除迟到结果。备用探测不能覆盖活动路径。
仅保留以下五类路径事件，沿用现有同类事件，不重复写入。示例中最后一行表示后续恢复尝试失败。

```text
ice_gather gen=2 attempt=1 ipv4=3 ipv6=2
ice_nomination gen=2 attempt=1 result=nominated elapsed_ms=51
ice_selected gen=2 attempt=1 remote_family=v6 remote_type=host
video_path gen=2 attempt=1 state=confirmed transport=ice_quic family=v6 first_frame_ms=430
ice_fallback gen=2 attempt=2 reason=nomination_timeout
```

失败原因只写可证实的阶段和结果。严禁记录原始地址、SDP、凭据、设备 ID、邀请码和含端点的原生异常原文。性能统计由验收工具离线汇总，无需新增采集服务、历史库或评分模型。

## 3. 地址族策略、原生实现和会话协议

### 3.1 设备设置与连接详情

Windows 和 Android Viewer 在「编辑设备 → 连接路径」下增加独立的「直连与 P2P 地址偏好」单选项。仅显示下列四项，默认选中「IPv6 优先」。说明文字为「优先模式允许使用另一地址族。仅用模式限制直连和 P2P。Relay 信令及中转不受此设置限制。」

| 显示值 | 持久化值 | 直连及 ICE 策略 |
| --- | --- | --- |
| IPv6 优先（默认） | preferIPv6 | 同等条件下先尝试 IPv6，保留 IPv4 |
| IPv4 优先 | preferIPv4 | 同等条件下先尝试 IPv4，保留 IPv6 |
| 仅 IPv6 | ipv6Only | 直连和 P2P 只允许 IPv6，禁止回退 IPv4 直连 |
| 仅 IPv4 | ipv4Only | 直连和 P2P 只允许 IPv4，禁止回退 IPv6 直连 |

- Viewer 按设备保存 addressFamilyPreference，未设置时使用 preferIPv6，无历史值专用迁移。编辑、复制和重启后保留选择。下次新会话生效，进行中的会话和恢复使用同一不可变快照。
- 先按已有连接路径限制筛选。仅 Relay 时置灰并说明「仅 Relay 模式不尝试直连」，连接路径切回「自动」时恢复原值。指定 IP 与仅用模式冲突时提示并阻止拨号，不悄悄覆盖配置。指定主机名只在其解析结果内过滤与排序。仅直连不得因此启用 Relay 或额外的 ICE 协商。保留视频 TCP/UDP 选择。
- 连接详情分别显示「设置偏好」「实际视频路径」「控制路径」。例如「IPv6 优先 / P2P · IPv4 / Relay · IPv4」。Relay 连接族仅取实际连接端点。无证据时不附地址族。若可确认，显示「未发现可用 IPv6 候选」「IPv6 探测超时」等原因，否则只展示结果。
- 两种仅用模式在限额和拨号前过滤手工、缓存、LAN、VPN、DNS 和自动候选，覆盖初始、补收、重连、迁移及恢复。IPv4-mapped 先归一为 IPv4。无匹配路径时，允许中转则继续 Relay，否则明确报告地址族不可用。IPv4 Relay 上建立控制并经 IPv6 P2P 发送视频完全合法。此限制针对对等连接，不改变 DNS、STUN 服务器或本机回环桥的地址族。对 NAT64/DNS64 按本机实际拨号端点分类，合成 AAAA 仅代表本端 IPv6，不能据此声明端到端原生 IPv6。无需猜测运营商前缀。双方独立执行限制，无法验证实际对等地址族时不得放行受限路径。

### 3.2 维护最小 libjuice 补丁

Windows 和 Android 当前锁定 v1.7.6，提交 `9924b454794e00237192c799b7d07d9c7b00af2e`。[ice.c](https://github.com/paullouisageneau/libjuice/blob/v1.7.6/src/ice.c#L426-L495) 已为同类 IPv6/IPv4 候选分配 8191/4095 的本地偏好基值。[juice.h](https://github.com/paullouisageneau/libjuice/blob/v1.7.6/include/juice/juice.h) 提供选中对查询，缺少动态地址族策略接口。[agent.c](https://github.com/paullouisageneau/libjuice/blob/v1.7.6/src/agent.c#L1080-L1225) 还按候选对成功状态和提名计时决定结果。优先级不能保证最终获选。

1. Windows 与 Android 共用 third_party/libjuice/patches/0001-address-family-preference.patch。scripts/build-ice.ps1 与 scripts/build-android-quic.sh 校验锁定 SHA，在干净临时副本执行 git apply --check 和 git apply，失败中止。缓存键包含补丁摘要、工具链及 ABI。连续构建两次不得污染基线。打包时逐架构验证 DLL/SO 的 Setter 导出与真实加载。仅新增下面一个公开函数，沿用现有库名，不引入补丁版本接口、能力位或新查询结构体。用构建清单追踪来源，导出检查本身无法识别同名错误实现。
2. 在公开头文件和实现增加下列接口。策略保存在每个 agent 的私有状态中，默认值为零，不扩展 juice_config_t 或改变已有 ABI。沿用原生锁和错误码，拒绝非法枚举及收集或建对开始后的变更。

```c
typedef enum juice_address_preference {
    JUICE_ADDRESS_DEFAULT = 0,
    JUICE_ADDRESS_PREFER_IPV4 = 1,
    JUICE_ADDRESS_PREFER_IPV6 = 2,
    JUICE_ADDRESS_IPV4_ONLY = 3,
    JUICE_ADDRESS_IPV6_ONLY = 4
} juice_address_preference_t;

JUICE_EXPORT int juice_set_address_preference(
    juice_agent_t *agent, juice_address_preference_t preference);
```

3. **先验证排序层。** 仅在 [agent_update_ordered_pairs](https://github.com/paullouisageneau/libjuice/blob/v1.7.6/src/agent.c#L2679-L2693) 引入稳定比较器。DEFAULT 完全沿用上游顺序。软偏好先保留原有类型、传输优先级，再于同等级内按规范化远端地址族排序，最后比较原始 pair priority，平分保留原序。使用一致的排序键，覆盖 local 为空的合成对；禁止混用会破坏传递性的逐对特判。保持 SDP、候选优先级公式、提名计时器、重传和 socket 架构不变。原生 DEFAULT 仅供初始化和测试，产品默认显式传入 PREFER_IPV6。

   | 双端实验 | 判定 |
   | --- | --- |
   | 同一组双栈候选，原版基线与补丁 DEFAULT，打乱输入顺序 | 同输入下两者排序和提名行为一致，比较器满足传递性 |
   | 两端均设同一种软偏好，分别测试 IPv4 和 IPv6，交换 controlling 角色 | 让同等级两族在提名前均检查成功，双方最终选择同一条首选族路径；检查实际提名和媒体，不能只断言数组顺序 |
   | 首选族黑洞、先后响应反转、角色切换、补收与 prflx 新增 | 另一族可用时仍能按预算连接，双方结果一致，无额外等待、重复提名或成功率退化 |

   记录双方有序列表、检查顺序、提名结果和耗时（测试中使用匿名编号）。若出现顺序与实际检查脱节、违反 ICE 优先级规则、双方不一致或可复现退化，先保留失败用例，再用候选优先级方案替换比较器。备选只调整本地地址族偏好基值，IPv4 优先时反转 8191/4095，覆盖合成对、prflx 与角色切换，保留对端声明和上游提名算法。重复同一矩阵，只交付一个实现。缺少双栈环境时标明未验证，禁止据此认定实验通过。
4. 仅用模式在原生层限制本地发布、远端描述与增量候选、候选对建立、入站 prflx 学习、触发检查和最终提名。禁止向被排除族的对等地址发起检查或发送媒体。保留 STUN 服务报文处理。托管层同步过滤，选中对若与限制冲突则终止该路径。不能靠调低分值实现硬限制。

### 3.3 单字段握手与创建入口

- 统一提升会话协议版本。Viewer 在现有 Hello 内增加唯一必填字段 addressFamilyPreference，使用表中四个字符串。Host 在批准前校验版本、字段存在性、唯一性与值域，校验成功将策略固定到会话并正常 Approved。无需回显、额外报文、能力标记或降级协商。缺失字段不得被反序列化为默认枚举值。版本不匹配提示同步更新，非法策略明确拒绝。同步修改 Packet、HostConnection.ValidateRequest、SessionClient.Connect、VideoHostSession.Handshake 以及登录交接和重连构包。
- 扩展 LibjuiceIceVideoPath.TryOpen(preference, …)，策略为无默认值的首个必填参数。收紧构造入口，测试和自检也显式传值。复用现有委托，无需独立工厂。按名称映射原生枚举，禁止直接强转。用 Cdecl 绑定 Setter，创建后立即调用，早于收集、设置远端描述和建对。库缺失、架构错误、缺少导出或 Setter 失败时释放资源，向上报告安装或初始化错误，禁止 TryOpen 吞错并转为普通网络回退。Guest 无设备配置时显式使用 PreferIPv6。
- 覆盖 SessionClient.Attachments、SessionClient.Recovery、VideoHostSession.Transport、TCP 重连后 ICE、Android 切网和所有 Viewer/Host 创建委托。每次重建使用新 agent，沿用会话策略。区分首次 ICE 与仅后台恢复，后者即使初始 IceVideo 为空也要携带策略。旧 generation 的回调不得覆盖活动路径。

#### 控制流同步

| 时点 | 双方行为 |
| --- | --- |
| 批准前无法使用 ICE | 在请求或批准包明确不启用初始 ICE，双方一致跳过对应交换，保持独立的后台恢复标记 |
| 已批准初始 ICE | 按顺序消费已约定的 TCP 候选，再执行 IceVideoProtocol.Exchange。无可用候选或收集超时也发送空描述并读完对端描述；任一侧声明未完成时按协议完成 refresh，禁止提前返回 |
| 双方完成交换 | 无可用对、提名或绑定失败时，若已协商 QUIC 媒体选择则仍执行 quic-media-choice-v2，允许 TCP 时用零预算表示放弃。仅 UDP 模式按原协议报告不可用，禁止绕过限制 |
| 后台恢复 | Host 发出 IceOffer 前无候选可结束本轮；发出后 Viewer 即使无候选仍按同一 sequence 回复空 IceDescription 并返回失败结果，Host 清理本轮，保留活动路径 |
| 报文非法、认证失败、流中断或无法继续同步 | 取消本轮并关闭失步连接，释放资源，禁止把后续帧当作本轮回复 |

同步修改双方读写状态机。空描述是合法的网络失败结果，格式错误必须单独处理。不得在控制流中插入单侧探测报文。

### 3.4 调度与回退

- 连接路径为「自动」时保留 LAN、VPN、历史地址和 Relay 信令并发。Host 沿用 auto 双栈和显式绑定约束。TCP 最多八条候选，检查多网卡场景，在限额前去重并交错保留可用 IPv4 和 IPv6，保留映射配额。排除 link-local、带 scope、组播等已有禁止地址。保留可路由内网和 VPN 地址。同等条件下按设备偏好排序，沿用并行 TLS 验证和固定指纹。
- 两种优先模式共用一个双栈 ICE agent，复用原 socket，不人为延迟另一族。TCP 在 DirectTcpCandidates.RankVerified 复用现有 40 ms 排名窗口及总超时，首个固定指纹验证通过后开始计时。在窗口内通过验证的连接中先求最短 TcpConnectDuration，再从不超过最短值 + 10 ms 的候选中选首选族最快者，否则取全局最快者。10 ms 是初始容差，避免逐对比较导致结果依赖完成顺序。仅用模式拨号前过滤，胜出时再次验证。及时释放落败及迟到连接。
- 保持初始收集 650 ms、可选补收 350 ms、总收集 1 s、提名 3 s 的现有预算。验证 IPv4-only STUN 下 IPv6 host 仍保留，分别测试双栈 STUN、无 STUN 和备用节点。检查原生缓冲区截断是否早于托管层分组。
- Relay 信令按当前流程启动，不增加额外等待。保留仅直连、强制中转和用户拒绝语义，身份失败不得降级绕过。
- 复用现有恢复和切换逻辑，不为地址族单独发起迁移。新路径确认前保留仍可用的旧路径，取消并释放落败任务。

## 4. Android 和双端展示

Android 检查发布 APK 中各目标 ABI 的 libjuice 加载、移动网络 IPv6 网卡枚举及 UDP 收发。复用现有网络监听，默认网络或地址集实质变化后合并短时重复通知，递增 generation，取消旧探测，以新 agent 重新收集。保留仍工作的媒体，按已有重连机制处理断网。Activity 重建不得重复注册监听，结束会话释放监听。验证 Wi-Fi、蜂窝、VPN、锁屏恢复和临时 IPv6 地址轮换。

Windows 与 Android 复用会话状态及本地化资源，主标签展示视频，详情分别展示控制和视频。示例为「直连 · LAN」「直连 · IPv6」「P2P · IPv4」「P2P · IPv6」「Relay · 中转」。LAN 与地址族分字段保存，LAN 需有网络范围证据。未知族仅显示「P2P」或「直连」。控制中转且视频走 IPv6 时显示「视频 P2P · IPv6，控制 Relay」。恢复中保留当前有效路径并标记探测状态，不展示候选为已连接。

## 5. 测试和合入条件

双端验证四种配置保存、置灰与恢复；新设备默认 preferIPv6，原生收到值 2，UI 无第五项。TCP 用可控时钟验证 IPv4/IPv6 耗时 10/11 ms 选 IPv6、10/80 ms 选 IPv4，反向偏好镜像验证。覆盖恰好 10 ms、超窗、乱序、指纹不符及取消。验证纯 IPv4 Relay 下 IPv6 视频可用。

原生测试覆盖 DEFAULT 分值、反向排序、同进程相反配置并发、非法参数、收集后设值、角色互换、合成候选、prflx 和 local 缺失时不误报。检查 NAT64、IPv4-mapped 和 ULA。两种仅用模式均注入另一族远端候选、映射地址和入站检查，抓包排除禁止族的对等探测或媒体，单独识别 Relay 与 STUN。仅 IPv6 + IPv4 Relay 时阻断 IPv6，应回落 IPv4 中转；再禁止中转应明确失败。对仅 IPv4 做镜像测试。

只用统一新版构建做端到端测试。用畸形包和故障注入验证版本、策略、原生安装错误均按预期被拒绝。逐项覆盖单侧空描述、仅一侧请求 refresh、提名失败、QUIC 绑定超时、后台空回复、TCP 重连恢复和过期 attempt。断言双方消息序列、下一帧类型、截止时间及资源释放，禁止重复审批或误断控制会话。

扩展 RelaxDesk.Tests 的 IceCandidateChecks、WindowsIceRelayChecks、LoopbackRelayChecks、HostListenChecks 及 RelaxDesk.Android.Tests。用假 agent、可控时钟和事件序列覆盖双栈限额、映射地址、缺少 Setter、提名后绑定失败、迟到回调、混合路径、重复切网和日志脱敏。测试使用生产过滤逻辑，回环例外仅限测试。运行现有 --host-listen、--loopback-relay 及新增检查，在实现 PR 中列出完整命令、平台与结果。

| 实机条件 | 验收证据 |
| --- | --- |
| 双端公网 IPv6，测试网络隔离 IPv4 媒体及直连 TCP，保留信令 | 双端各自观察到远端 v6、绑定、首帧和持续输入均成功，抓包核实外层 UDP 为 IPv6 |
| IPv4 CGNAT 加双栈，STUN 仅 IPv4 | IPv6 host 参与检查，不能因 v6_srflx=0 被排除 |
| IPv4-only、单端 IPv6、IPv6 黑洞 | IPv4 及时参与，不能额外等待一轮提名，失败按策略回退 |
| UDP 被阻、TCP 可达，随后两者均不可达 | 分别验证 TCP 和 Relay，禁止误报 P2P |
| IPv6 延迟或丢包更高，已存在稳定 IPv4 | 不因 IPv6 可见强制切换 |
| Android Wi-Fi 与蜂窝往返切换，旧回调迟到 | 路径重新确认，无陈旧标签、重复会话或持续资源增长 |

同设备、同网络、相同版本配置下交替运行 main 基线和改版，每个关键场景每版建议至少 30 次，分别统计 Windows 和 Android。以批准且未被用户取消的自动连接为分母，失败计入；记录 10 秒内有效首帧率、10 秒时各视频路径占比及未连接数、60 秒内中转升级率（以初始中转为分母）、首帧 P50/P95 和卡顿时长。单列具备双端 IPv6 候选的子集，报告分子与分母。

建议发布门槛为可控 IPv6 正向用例有完整证据、身份与路径误报为零、IPv4 成功率无可复现下降、同条件首帧 P95 增幅不超过 10%。样本不足或网络波动时扩大复测，不能据此宣称普遍提升。未完成真机验证时明确标记，禁止把未测项标为通过。交付脱敏日志、对照表和整套构建版本清单。
