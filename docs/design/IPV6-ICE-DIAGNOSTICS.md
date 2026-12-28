# Relay ID 会话的 IPv6 直连、ICE 打洞与路径诊断

状态为待实现。本文补充 [自适应连接设计](ADAPTIVE-CONNECTIVITY.md)，面向 Windows Host、Windows Viewer 和 Android Viewer。目标是在双端 IPv6 可达时减少视频中转，同时保持 IPv4 成功率、首帧速度和弱网连续性。当前没有跨运营商成功率基线。

## 1. 先确认现有边界

| 代码入口（相对 src） | 已有行为 | 本次工作 |
| --- | --- | --- |
| RelaxDesk.Core/Transport/DirectTcpCandidates.cs | 枚举、过滤、验证 TCP 候选 | 检查截断前双栈覆盖，记录获选端点族 |
| RelaxDesk.Core/Transport/IceVideoProtocol.cs | 按地址族和 host/srflx 分组轮取，支持 ice-refresh-v2，已有 ice_gather 和 ice_nomination | 保持 24 条和小于 4096 ASCII 字节的限制，区分本地、远端、实际候选对 |
| RelaxDesk.Core/Transport/LibjuiceIceVideoPath.cs | libjuice 收集和检查，QUIC 通过本地 UDP 桥转发 | 获取原生选中对，核查双栈构建和真机表现 |
| RelaxDesk.Core/Connection/SessionClient.Attachments.cs | 收到候选后启动 TCP 探测，与 ICE 交换重叠，QUIC 建立后取消 TCP 探测 | 补齐 Viewer 诊断回调，跟踪初始绑定、回退与恢复 |

Relay ID 是发现入口。控制、视频、文件可能走不同路径。以实际承载视频的传输为主要指标。全球 IPv6 可减少 NAT 障碍，仍受路由、状态防火墙和 UDP 策略影响。IPv6 host 对可直接完成连通性检查，不能要求必须出现 IPv6 srflx。仅有 ULA 也不能推断公网可达。

## 2. 第一批提交，先建立可验证的路径证据

1. 对照仓库锁定的 libjuice 头文件、Windows DLL 和 Android 各发布 ABI 的导出表，核对 juice_get_selected_candidates / juice_get_selected_addresses 是否存在及其签名、缓冲区和返回值。按实际版本封装可选读取接口。原生库缺失沿用当前回退；仅缺少查询符号、解析失败或读取超时时返回 unknown，不影响连接。持有有效 agent 引用，在销毁前读取，避免回调与 Dispose 竞态。
2. 提名成功后读取本地和远端候选类型、地址族。只取得地址时类型留空。规范化 IPv4-mapped IPv6，族不一致时保留两端信息并将展示族置为 unknown。不得从 STUN 服务器、SDP 顺序、Relay 地址、TCP 探测结果或本机 QUIC 回环地址推断 ICE 地址族。保留 IPv4 回环桥。候选对变化时重新读取，无法确认时清除旧值。
3. Core 维护不可变路径快照，包含会话内 generation、attempt、通道、传输、地址族、证据来源、状态和原因。按 generation 丢弃过期回调。提名仅记录选中对；QUIC 身份校验和媒体绑定成功且发送端切换后记录激活，Viewer 收到该路径首个有效视频帧后确认生效。TCP 取实际验证通过并接管视频的连接。重连、回退、恢复、断开均更新快照，备用路径不得覆盖活动路径。
4. 将 Host 和 Viewer 初始及后台恢复日志接到同一事件模型。保留现有字段，下列为新增事件示例，数值仅作格式示意。

```text
ice_candidates gen=2 attempt=1 side=remote phase=initial v4_host=1 v6_host=2 v4_srflx=1 v6_srflx=0
ice_selected gen=2 attempt=1 local_family=v6 remote_family=v6 local_type=host remote_type=host
video_path gen=2 attempt=1 state=active transport=ice_quic family=v6 bind_ms=82
video_path gen=2 attempt=1 state=confirmed transport=ice_quic family=v6 first_frame_ms=430
video_path gen=2 attempt=2 state=fallback transport=relay family=unknown reason=quic_bind_timeout
```

记录 initial/refresh、收集耗时、候选过滤前后数量、提名耗时和实际可得的 RTT、丢包率及采样窗口。不可得时省略。首帧从用户发起连接计时，另记审批等待。原因至少覆盖原生库不可用、无可用候选、无共同地址族、提名超时、身份拒绝、绑定失败、网络变化、用户取消和竞争取消。没有证据时只报阶段失败。禁止写入原始 IP、SDP、凭据、设备 ID、邀请码及含端点的原生错误原文。仅记录状态变化和限频摘要。

## 3. 第二批提交，提供可见的双栈偏好

### 3.1 设备设置与连接详情

Windows 和 Android Viewer 在「编辑设备 → 连接路径」下增加独立的「直连与 P2P 地址偏好」单选项。仅显示下列四项，默认选中「IPv6 优先」。说明文字为「优先模式允许使用另一地址族。仅用模式限制直连和 P2P。Relay 信令及中转不受此设置限制。」

| 显示值 | 持久化值 | 直连及 ICE 策略 |
| --- | --- | --- |
| IPv6 优先（默认） | preferIPv6 | 同等条件下先尝试 IPv6，保留 IPv4 |
| IPv4 优先 | preferIPv4 | 同等条件下先尝试 IPv4，保留 IPv6 |
| 仅 IPv6 | ipv6Only | 直连和 P2P 只允许 IPv6，禁止回退 IPv4 直连 |
| 仅 IPv4 | ipv4Only | 直连和 P2P 只允许 IPv4，禁止回退 IPv6 直连 |

- Viewer 按设备本地保存 addressFamilyPreference。新设备、缺失值、旧值 `auto` 和未知的本地值均按 `preferIPv6` 读取，下次保存写入规范值。其余三种有效选择原样保留。编辑、复制和重启后保留选择。下次新建会话读取，当前会话及其后台恢复沿用连接时的快照。无需修改 Host 设置。
- 先按已有连接路径限制筛选。仅 Relay 时置灰并说明「仅 Relay 模式不尝试直连」，连接路径切回「自动」时恢复原值。指定 IP 与仅用模式冲突时提示并阻止拨号，不悄悄覆盖配置。指定主机名只在其解析结果内过滤与排序。仅直连不得因此启用 Relay 或额外的 ICE 协商。保留视频 TCP/UDP 选择。
- 连接详情分别显示「设置偏好」「实际视频路径」「控制路径」。例如「IPv6 优先 / P2P · IPv4 / Relay · IPv4」。Relay 连接族仅取实际连接端点。无证据时不附地址族。若可确认，显示「未发现可用 IPv6 候选」「IPv6 探测超时」等原因，否则只展示结果。增加 preference、policy_applied 和实际族诊断字段，区分 TCP 与 ICE。
- 两种仅用模式在限额和拨号前过滤手工、缓存、LAN、VPN、DNS 和自动候选，覆盖初始、补收、重连、迁移及恢复。IPv4-mapped 先归一为 IPv4。无匹配路径时，允许中转则继续 Relay，否则明确报告地址族不可用。IPv4 Relay 上建立控制并经 IPv6 P2P 发送视频完全合法。此限制针对对等连接，不改变 DNS、STUN 服务器或本机回环桥的地址族。

### 3.2 维护最小 libjuice 补丁

Windows 和 Android 当前锁定 v1.7.6，提交 `9924b454794e00237192c799b7d07d9c7b00af2e`。[ice.c](https://github.com/paullouisageneau/libjuice/blob/v1.7.6/src/ice.c#L426-L495) 已为同类 IPv6/IPv4 候选分配 8191/4095 的本地偏好基值。[juice.h](https://github.com/paullouisageneau/libjuice/blob/v1.7.6/include/juice/juice.h) 提供选中对查询，缺少动态地址族策略接口。[agent.c](https://github.com/paullouisageneau/libjuice/blob/v1.7.6/src/agent.c#L1080-L1225) 还按候选对成功状态和提名计时决定结果。优先级不能保证最终获选。

1. 在 third_party/libjuice/ 放置 VERSION、README.md 和 patches/0001-address-family-preference.patch。记录上游 URL、版本、完整 SHA、补丁顺序、许可证与升级复测方法。修改 scripts/build-ice.ps1 和 scripts/build-android-quic.sh，保持原有干净检出及 SHA 校验。在独立临时源码副本执行 git apply --check 和 git apply，再从该副本构建。失败终止，缓存键包含补丁摘要、工具链及 ABI。连续构建两次不得污染基线。校验发布包实际包含的 DLL 和各 ABI 的 SO 导出及运行行为。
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

3. 将策略显式传入 ice_compute_priority 及涉及的内部调用链。原生 DEFAULT 与 IPv6 优先均保持 IPv6/IPv4 为 8191/4095，IPv4 优先反转为 4095/8191。保留类型、传输、接口序号、组件和 controlling/controlled 规则。覆盖本地 host、srflx、prflx、缺少本地候选时的合成优先级和角色切换后的重算。保持对端声明的优先级。禁止仅重排 SDP 或删掉非首选族实现软偏好。`JUICE_ADDRESS_DEFAULT = 0` 仅供原生初始化、上游兼容及内部回退，不在 UI、持久化或新协议中作为可选策略。默认设备连接显式传入 `JUICE_ADDRESS_PREFER_IPV6 = 2`，TCP 同等条件下也优先 IPv6。额外提名等待只做独立实验。
4. 仅用模式在原生层限制本地发布、远端描述与增量候选、候选对建立、入站 prflx 学习、触发检查和最终提名。禁止向被排除族的对等地址发起检查或发送媒体。保留 STUN 服务报文处理。托管层同步过滤，选中对若与限制冲突则终止该路径。不能靠调低分值实现硬限制。

### 3.3 托管接入和兼容

- 在 LibjuiceIceVideoPath.cs 用 Cdecl、现有 Agent 安全句柄及显式 int 枚举绑定新函数。创建后、收集或设置远端描述前调用并检查返回值。配置按名称映射，禁止依赖 UI 顺序。每次恢复创建的新 agent 重用会话策略。并行会话不得共享全局设置。
- 在已有认证握手的可选能力中新增拟议 ice-address-policy-v1。Viewer 提供策略，Host 确认有效值，双方在首次收集前应用。检查预创建和预收集时机，必要时延迟收集或重建未投入使用的 agent。沿用有序控制消息，旧端不额外读写。Host 的接口限制和安全策略优先。
- 未协商、缺少导出或调用失败时，两种软偏好仍应用于 TCP，ICE 双端恢复默认并显示「P2P 使用原生默认策略」，记录 ice_policy=unsupported。硬限制下若无法确认双端执行则跳过 ICE，仅保留符合策略的直连及允许的 Relay。记录请求值、实际值、跳过原因，禁止静默放宽。若功能开关关闭也遵循此规则。

### 3.4 调度与回退

- 连接路径为「自动」时保留 LAN、VPN、历史地址和 Relay 信令并发。Host 沿用 auto 双栈和显式绑定约束。TCP 最多八条候选，检查多网卡场景，在限额前去重并交错保留可用 IPv4 和 IPv6，保留映射配额。排除 link-local、带 scope、组播等已有禁止地址。保留可路由内网和 VPN 地址。同等条件下按设备偏好排序，沿用并行 TLS 验证和固定指纹。
- 以各路径已获授权且具备拨号条件为时间零点。两种软偏好模式下 IPv6 与 IPv4 UDP 默认同时交给同一 ICE agent，复用原 socket。先检查原生候选优先级和实际检查顺序。SDP 重排不能保证提名顺序。若当前库无可控接口，保留原生调度并报告限制。仅在有原生支持且可对照测试时在显式优先模式试验非首选族延后 0–100 ms，首选族缺失或明确失败立即放行另一族。禁止串行等待首选族超时。
- 保持初始收集 650 ms、可选补收 350 ms、总收集 1 s、提名 3 s 的现有预算。验证 IPv4-only STUN 下 IPv6 host 仍保留，分别测试双栈 STUN、无 STUN 和备用节点。检查原生缓冲区截断是否早于托管层分组。兼容旧端单轮交换。
- Relay 信令立即可用。500–1000 ms 仅作为已认证且协议允许并发媒体时的中转首帧实验窗口。当前控制流有序交换期间禁止插入额外读写或提前取消可用连接。若需新协议，另立能力协商设计，本次沿用现有回退。保留仅直连、强制中转和用户拒绝语义，身份失败不得降级绕过。
- 首个安全可用路径优先。仅在质量相近时采用显式偏好。复用已有恢复机制，按同一窗口的 RTT、丢包和卡顿验证改善后再切换，保留旧路径至新路径确认，失败回滚。缺少可比指标时不为地址族主动迁移。取消落败任务并释放 socket，避免重复审批、重复输入和频繁切换。

## 4. 第三批提交，Android 和双端展示

Android 检查发布 APK 中各目标 ABI 的 libjuice 加载、移动网络 IPv6 网卡枚举及 UDP 收发。复用现有网络监听，默认网络或地址集实质变化后合并短时重复通知，递增 generation，取消旧探测，以新 agent 重新收集。保留仍工作的媒体，按已有重连机制处理断网。Activity 重建不得重复注册监听，结束会话释放监听。验证 Wi-Fi、蜂窝、VPN、锁屏恢复和临时 IPv6 地址轮换。

Windows 与 Android 共用快照及本地化资源，主标签展示视频，详情分别展示控制、视频和文件。示例为「直连 · LAN」「直连 · IPv6」「P2P · IPv4」「P2P · IPv6」「Relay · 中转」。LAN 与地址族分字段保存，LAN 需有网络范围证据。未知族仅显示「P2P」或「直连」。控制中转且视频走 IPv6 时显示「视频 P2P · IPv6，控制 Relay」。恢复中保留当前有效路径并标记探测状态，不展示候选为已连接。

## 5. 测试和合入条件

两端 Viewer 分别验证四种配置的保存、旧数据升级、模式置灰与恢复。固定同等条件验证两种优先顺序对称，默认 IPv6 优先不额外等待。断言新设备与旧 auto 均选择 preferIPv6、原生收到值 2，UI 无第五项，原生零值仍与未打补丁的上游一致。分别模拟首选族缺失、黑洞、原生不支持及切网，断言设置不变、实际标签随路径更新。增加 IPv4-only Relay + 双栈双方 + IPv6 优先用例，验证 IPv4 信令保持可用且视频可经 IPv6 承载。

原生测试覆盖默认排序与未打补丁版本一致、反向优先、同进程相反配置的两个 agent、非法参数、收集后设值、角色互换、合成候选及 prflx。新旧 Host/Viewer 交叉测试缺失导出及能力拒绝。分别在两种仅用模式下注入另一族远端候选、映射地址和入站检查，抓包验证没有被禁止族的对等探测或媒体，单独识别 Relay 与 STUN 流量。仅 IPv6 + IPv4 Relay 下阻断 IPv6，确认回落 IPv4 中转；再禁止中转应明确失败。对仅 IPv4 做镜像测试。

扩展 RelaxDesk.Tests 的 IceCandidateChecks、WindowsIceRelayChecks、LoopbackRelayChecks、HostListenChecks 及 RelaxDesk.Android.Tests。用假 agent、可控时钟和事件序列覆盖双栈限额、映射地址、旧端、查询符号缺失、提名后绑定失败、迟到回调、混合路径、重复切网和日志脱敏。测试使用生产过滤逻辑，回环例外仅限测试。运行现有 --host-listen、--loopback-relay 及新增检查，在实现 PR 中列出完整命令、平台与结果。

| 实机条件 | 验收证据 |
| --- | --- |
| 双端公网 IPv6，测试网络隔离 IPv4 媒体及直连 TCP，保留信令 | 原生 v6/v6 选中对、绑定、首帧和持续输入均成功，抓包核实外层 UDP 为 IPv6 |
| IPv4 CGNAT 加双栈，STUN 仅 IPv4 | IPv6 host 参与检查，不能因 v6_srflx=0 被排除 |
| IPv4-only、单端 IPv6、IPv6 黑洞 | IPv4 及时参与，不能额外等待一轮提名，失败按策略回退 |
| UDP 被阻、TCP 可达，随后两者均不可达 | 分别验证 TCP 和 Relay，禁止误报 P2P |
| IPv6 延迟或丢包更高，已存在稳定 IPv4 | 不因 IPv6 可见强制切换 |
| Android Wi-Fi 与蜂窝往返切换，旧回调迟到 | 路径重新确认，无陈旧标签、重复会话或持续资源增长 |

同设备、同网络、相同版本配置下交替运行 main 基线和改版，每个关键场景每版建议至少 30 次，分别统计 Windows 和 Android。以批准且未被用户取消的自动连接为分母，失败计入；记录 10 秒内有效首帧率、10 秒时各视频路径占比及未连接数、60 秒内中转升级率（以初始中转为分母）、首帧 P50/P95 和卡顿时长。单列具备双端 IPv6 候选的子集，报告分子与分母。

建议发布门槛为可控 IPv6 正向用例有完整证据、身份与路径误报为零、IPv4 成功率无可复现下降、同条件首帧 P95 增幅不超过 10%。样本不足或网络波动时扩大复测，不能据此宣称普遍提升。未完成真机验证时明确标记，调度实验默认关闭，诊断可独立合入。交付脱敏日志、对照表和回退开关说明。
