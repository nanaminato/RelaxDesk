# 下一阶段主线：设备 ID、异地连接、P2P 与低端设备性能

自建服务器的控制端准入见[Viewer 邀请码与撤销命令](RELAY-VIEWER-ACCESS.md)。可单独开放访客 P2P 协商，访客直连失败时不回退到中继。

状态：阶段 A–D 已接入设备目录、Relay 和 Windows ICE/STUN UDP 视频。阶段 E 已接入 Android 可选原生数据报路径和切网重连，Windows 文件、剪贴板和音频已接入 QUIC 可靠流。Windows 和 Android 已接入审批后的 QUIC 控制流和 TCP 重连。Android x86_64 模拟器已验证原生 QUIC、出画及默认网络切换后的重连。Windows 双机 IP 直连已完成基本业务实测，双机设备 ID、ARM64 实机和跨 NAT 验收待完成。

### 阶段 A 实现与验证

- Windows 和 Android 使用同一个 `SessionClient`。`ISessionTransport` 为控制、备用 TCP 视频、文件、富剪贴板、反向文件剪贴板、音频和富剪贴板恢复分别打开可靠流。默认实现延续 TCP 直连，Host 继续通过现有监听器接受连接。
- Host TLS 证书验证、密码、设备证明、首次本机批准和业务通道绑定继续由会话协议处理。传输提供方只有返回可直达的 Host 地址时，客户端才会协商现有 QUIC 视频及其恢复功能。中转提供方应省略这一地址。
- 运行 `dotnet run --project src/RelaxDesk.Tests` 检查会话、认证与各传输通道。运行 `dotnet run --project src/RelaxDesk.Tests -- --clipboard-recovery-tls` 检查富剪贴板恢复，包括证书替换拒绝。替代传输测试通过现有仅限回环的 TCP 转发器，验证可替换流和端到端 TLS，跨 NAT 中转需要阶段 C 验证。
- 性能基线沿用[现有 Android LAN 报告](../../benchmarks/2026-11-28-s9380-60fps-drops.md)。后续实机用同一 Host、低端 Android 平板、编解码路径和持续滚动负载，先复测 LAN，再对照 P2P 与 Relay。采集实际变化帧率、接收和解码队列、Surface 提交、丢帧及 CPU/GPU/温度。具体采集入口见[采集方法](../benchmarks/BENCHMARK-COLLECTION.md)。Windows/Android 实机回归和低端平板基线待测，阶段 A 的完整退出条件仍待验收。

### 阶段 B 设备目录

自建服务使用 .NET 11 ASP.NET Core 和 SQLite。按单进程部署，备份数据卷可保留服务器命名空间、设备 ID 和撤销状态。以下命令使用 PowerShell，证书应受客户端信任并匹配服务域名。将 `Kestrel__Certificates__Default__Password` 通过部署环境的密钥配置注入服务。

```powershell
$env:Directory__Database = 'D:/RelaxDeskData/rendezvous.db'
$env:Kestrel__Certificates__Default__Path = 'D:/RelaxDeskData/directory.pfx'
dotnet run --project src/RelaxDesk.Rendezvous -- --urls 'https://0.0.0.0:8443'
```

先创建数据库所在的目录。客户端在保存、查询、激活或申请授权时通过 `GET /v1/directory` 自动获取服务器 ID（UUID）。首次使用请在管理后台概览核对 ID，再确认保存。已有记录或二维码提供的 ID 仍须匹配。一个数据库同时由一个进程打开，数据库重建会生成新命名空间。

注册、心跳和撤销分别通过 `POST /v1/directory/challenge` 和 `POST /v1/directory/proof` 完成。P-256 私钥签名绑定服务器 UUID、一次性随机数、操作、公钥及注册时的 Host TLS SHA-256 指纹。挑战 30 秒过期，在线租约 90 秒过期。进程重启或租约过期后，使用同一私钥重新注册可恢复相同 ID。永久撤销保留旧 ID 和公钥占位，该密钥无法再次注册。

`DeviceDirectoryClient` 提供上述操作及 `Lookup`。查询使用 `POST /v1/directory/lookup`，返回所属服务器和在线设备绑定。未知、离线和已撤销 ID 的结果相同。所有接口要求 HTTPS，带请求大小、连接数和请求速率上限。服务端仅保存设备公钥、Host 指纹、ID 和撤销状态，客户端负责保管本地私钥。目录指纹是持有设备密钥者提交的声明，Viewer 后续接入时仍需执行独立的 Host 指纹核对和首次本机批准。

Windows Host 和 Viewer 在保存设置前连接目录服务并验证其 UUID。若证书的地址与有效期正确，且证书链仅因根证书不受信任或链不完整而失败，界面会显示证书 SHA-256 指纹供用户核对。确认后以该指纹重试验证，并将指纹与地址和 UUID 一起保存在当前用户的 RelaxDesk 设置内。目录 HTTPS 和中继 WSS 使用同一份信任。已固定的证书更换后，需要重新打开设置并保存以确认新证书。

1. Host 在「设置 → 服务器设置」中勾选「使用自建服务器」，填写 HTTPS 地址后点击「保存」。默认勾选「使用系统代理」，设备目录 HTTPS 和 Relay WSS 均使用当前进程的默认代理。取消勾选后，这两类连接直连。保存会按新选择重新连接目录和 Relay，正在通过该 Relay 的会话可能断开。代理选择不改变证书校验。开始共享后，HostShell 使用独立的当前用户 Windows CNG 非导出密钥注册该 Host 的 TLS 指纹，并每 30 秒续期。共享页显示在线状态，可复制设备 ID。
2. Windows Viewer 用「按 ID 查询」按钮，Android Viewer 用更多菜单中的「按 ID 查询」。从已保存的 Relay 服务器列表选择服务器并填写被控端的 9 位设备 ID；需要新服务器时在设置或查询窗口的「管理服务器」中添加并核对服务器 ID 和证书。查询在线后点击「通过 Relay 连接」，再输入 Host 用户名和密码。核对 Viewer 对话框和 Host 显示的 TLS 指纹，首次连接按 Host 的准入策略批准。Windows Viewer 显示实际 TLS 指纹供确认并记住，后续连接复用相同指纹。目录或 Host 提供的指纹与记录不一致时，连接会在发送密码前停止。更换 Host 证书后，可对选中的设备清除证书记录，再核对新指纹。勾选「记住密码」后，成功登录的凭据会按目录地址、目录 UUID 和设备 ID 保存在 Windows 凭据管理器。IP／域名直连入口仍可用。
3. 停止共享或关闭目录设置会停止心跳，服务端现有在线记录在租约到期后消失。目录不可用时，本地共享及直连继续运行。关闭自建目录设置会恢复仅直连。

Windows 和 Android Viewer 点击「查询设备」时会先验证目录服务器的 HTTPS 证书和 UUID。如果发现可核对的自签证书，会显示其 SHA-256 指纹。确认后，Viewer 使用该指纹重新验证服务器，通过后保存目录设置并继续查询。该指纹也用于 Relay 的 WSS 连接，信任范围限定在 RelaxDesk 应用内。这一步核对的是目录服务器证书。进入远程会话前，Viewer 仍按第 2 步核对 Host 证书。

`dotnet run --project src/RelaxDesk.Tests -- --device-directory` 启动回环 HTTPS 服务，使用临时 SQLite 库和可控时钟，覆盖伪造、重放、过期、撤销、ID 冲突、自动注册、心跳和恢复。HostShell 与 Viewer 的 `--directory-ui-contracts` 校验 Windows 界面入口、设置验证和查询展示。实机 Windows／Android 和跨网络验收留到后续。

### 阶段 C 自建 Relay

同一服务端口提供 HTTPS 目录和 WSS 信令／转发。Host 出站建立经过设备私钥授权的信令连接，并为每个通道主动打开数据连接。Host 桥只连接当前共享进程的本地监听地址。Viewer 使用会话临时 P-256 密钥签名通道申请，服务端按设备、会话、角色、通道和序号匹配，Host 侧通道票据一次有效。控制、视频、文件、富剪贴板及恢复、反向文件剪贴板和音频各用独立的可靠字节流。服务端外层 TLS 终止后转发的是内层 Host TLS 密文。密码、设备证明、审批和业务通道绑定仍在内层完成。首次手动 Relay 连接会再次提示核对真实 Host TLS 指纹。Relay 凭据和选中的 ID 不写入直连历史或凭据库。

在仓库根目录构建和运行 Linux 容器。将受客户端信任、匹配域名的 PFX 放在 `/srv/relaxdesk/certs`，并在部署环境中注入其密码。容器使用非 root 的 `app` 用户，需能读取该 PFX。SQLite 命名卷保留服务器 UUID 和设备登记。

```bash
dotnet publish src/RelaxDesk.Rendezvous -c Release -p:UseAppHost=false -o build/relay-publish
docker build -f packaging/relay/Dockerfile -t relaxdesk-relay build/relay-publish
docker run -d --name relaxdesk-relay --restart unless-stopped -p 8443:8443 \
  --mount type=volume,src=relaxdesk-relay-data,dst=/data \
  --mount type=bind,src=/srv/relaxdesk/certs,dst=/certs,readonly \
  -e Kestrel__Certificates__Default__Path=/certs/relay.pfx \
  -e Kestrel__Certificates__Default__Password relaxdesk-relay
```

只需对外提供服务的 8443/TCP 或自选 HTTPS 端口。使用反向代理时保留 WebSocket 升级并以 HTTPS 连接服务。健康检查为 `GET /healthz`。指标通过 .NET `RelaxDesk.Relay` Meter 暴露转发字节数与活跃隧道数，无设备标签。默认每通道每方向 8 MiB/s、双向合计 16 GiB、空闲 3600 秒，可用 `Relay__BytesPerSecond`、`Relay__ChannelByteLimit`、`Relay__IdleSeconds` 调整。目录和 Relay 仍按单进程部署。Android 的远控能力沿用 Android Viewer 当前支持的范围。

```powershell
dotnet build RelaxDesk.sln -c Release
dotnet run --project src/RelaxDesk.Tests -c Release --no-build -- --relay-host src/RelaxDesk.Host/bin/Release/net11.0-windows/RelaxDesk.Host.dll
```

上述检查从设备 ID 开始，经本机 HTTPS/WSS 中转到合成 Windows Host，覆盖内层证书替换拒绝、密码和首次批准、画面、合成输入、文件、剪贴板、音频和断开。后续用独立网络上的 Host 和 Viewer 按同一清单验证双机和跨 NAT，记录链路、断网恢复及控制流在文件并发下的尾延迟。

独立容器回归可用 `dotnet run --project src/RelaxDesk.Tests -c Release -- --relay-container https://127.0.0.1:<端口> <签发证书.cer> <RelaxDesk.Host.dll>`。测试仅接受回环 HTTPS，以传入证书建立测试专用信任根，并强制视频和所有业务通道走容器的 WSS。合成 Host 使用 `RelaxDeskNativePath` 构建参数装入 `RelaxDesk.Native.dll`。本机 Linux 容器验收确认服务以非 root 用户运行，`/healthz` 正常，保留 SQLite 命名卷重启后 `/v1/directory` 返回相同 UUID。使用 Docker 动态端口时，重启后重新读取端口。

可按部署容量调低并发上限。配置项 `Relay__MaxHosts`、`Relay__MaxSessions`、`Relay__MaxSessionsPerHost` 和 `Relay__MaxPendingChannels` 默认分别为 128、128、4 和 256。各项最小值为 1，最大值为各自默认值。Host 信令断开后释放会话和未配对通道名额。通过认证的通道申请在待配对队列满时收到 HTTP 503，客户端可按恢复策略重试。

`relaxdesk.relay.channel_events` 以固定的 `outcome` 统计配对成功、授权拒绝、配对容量耗尽、配对超时、通道配额耗尽和空闲超时（`idle_timeout`）。指标不带设备 ID、票据或网络地址。运行 `dotnet run --project src/RelaxDesk.Tests -c Release -- --device-directory` 可验证生产 HTTPS/WSS 路径。测试将文件通道额度设为 128 KiB，将空闲超时设为 30 秒，验证文件流达到上限后关闭、无流量的音频通道到期关闭，以及双向 TLS 控制连接仍可传输数据。

`relaxdesk.relay.forwarded_bytes` 使用固定的 `channel` 和 `direction` 标签。独立 Relay 回归通过传入的签发证书验证初次 HTTPS 连接，并记录已验证的服务端证书指纹供后续备用目录连接使用。该流程不需要修改操作系统的信任库。

`Relay__PairTimeoutSeconds` 默认 12 秒，可设为 1–12 秒。Host 未在期限内连接对应通道时，Relay 关闭等待连接，票据随即失效，并释放待配对名额。回环测试验证超时后新会话可复用名额。

同一回环检查将会话容量设为 3，验证多个已配对会话同时转发、拒绝超额申请、拒绝用另一 Viewer 的身份绑定通道，以及断开一个会话后新会话接续转发。服务停止后，活跃隧道计数归零。

运行 `dotnet run --project src/RelaxDesk.Tests -c Release -- --relay-soak 600` 可重复执行 10 分钟的并发建连、传输、退出和容量回收。持续时间可设为 1–1800 秒。检查会验证每轮数据、保留同一条端到端 TLS 控制连接，并检查服务停止后活跃隧道归零。输出 Relay 转发字节数、平均吞吐及每约 10 秒的工作集、专用内存、句柄数和累计 CPU 时间。进程采样包含同进程的服务和回环客户端，可用于比较同一工作负载的趋势。独立服务的部署容量及真实网络性能仍需按部署环境测量。

Windows 本机使用 `--relay-soak 120` 完成 107 轮，121.3 秒内转发 112,303,248 字节，平均 904.4 KiB/s，关停后活跃隧道归零。最后一次采样为工作集 118.7 MiB、专用内存 49.6 MiB、765 个句柄、累计 CPU 时间 14.20 秒。该吞吐由测试的发送节奏决定，独立服务的饱和吞吐需另外测量。

构建当前 Relay 镜像后，可用 PowerShell 运行 `./scripts/test-relay-container-soak.ps1 -Image relaxdesk-relay -Seconds 120`。脚本将独立容器绑定到本机回环，设置三会话容量，约每 10 秒记录容器 CPU、内存、任务数和网络字节数。客户端每 30 秒续租 Host 目录记录，校验每轮双向数据、超额拒绝和退出后的容量回收。客户端日志中的进程资源属于负载客户端，服务数据见 `container.log`。脚本结束时清理临时容器和数据卷，保留日志。

从 `cdb0eec` ZIP 解包的独立 Windows Relay 进程以 `Relay__MaxSessions=3` 运行同一 HTTPS/WSS 耐久客户端 120 秒。完成 106 轮并发建连、传输与退出，校验了 111,149,056 字节，平均有效负载约 898.0 KiB/s，结束后健康检查通过。独立服务的最后一次采样为工作集 84.4 MiB、专用内存 37.3 MiB、691 个句柄，采样期间增加 6.94 秒 CPU 时间。该结果代表受节奏和容量限制的回环负载。日志及服务端采样见 `build/adaptive-relay-standalone-soak/verified-test.stdout.log` 和 `build/adaptive-relay-standalone-soak/verified-relay-process-samples.csv`。

独立 Linux Relay 在 120.2 秒内完成 106 轮，验证了 111,149,056 字节业务载荷，平均 903.2 KiB/s。容器内存采样峰值 59.38 MiB，启动后的采样为 40–41 个任务，最后一个负载采样的 CPU 为 5.14%。该结果对应单机回环和三会话负载，部署容量仍按实际流量与硬件测量。

更新 HTTPS 证书时，先准备好匹配原域名且受客户端信任的新 PFX，再停止容器、替换挂载目录中的 PFX 并启动容器。PFX 密码变化时用新的环境变量重建容器，继续挂载原 SQLite 数据卷。启动后检查 `/healthz` 和 `/v1/directory`，确认服务器 UUID 保持一致，再检查 Host 重新上线。重启会断开当前中转会话，客户端和 Host 需重新获取票据。自动化覆盖重启后原有设备 ID、撤销记录、旧票据失效，以及替换证书后的 TLS 信任检查。

### 阶段 D Windows UDP 视频

设备 ID 会话在通过 Host 审批后，经端到端 TLS 控制流交换 ICE 描述。libjuice 负责 UDP 候选、STUN 和候选对提名。本机回环桥将 MsQuic 的加密数据报交给 libjuice 实际用于探测的 UDP socket，复用同一个 NAT 映射。QUIC 仍验证已经确认的 Host TLS 证书，沿用一次性视频绑定票据。Windows Viewer 的窗口标题、全屏连接栏和连接统计分别显示视频与控制的实际路径。使用 P2P 视频和 Relay 控制时，两条路径分别标注，视频回退后随当前路径更新。

自动模式下，双方支持直连 TCP 时，Host 在已审批的控制连接中提供最多八个监听候选。候选可含 LAN 和 Host 网卡上的公网地址。部署方已有端口映射或透明 TCP 转发时，可在启动 Host 前设置 `RELAXDESK_PUBLIC_TCP_ENDPOINTS`，填写逗号分隔的 IP 和外部端口，例如 `203.0.113.24:443,[2001:db8::24]:8443`。使用实际分配的地址，并将外部端口转到 Host 的监听端口。最多接受四个配置候选，其余位置留给监听地址。

Windows Host 也会通过系统 UPnP NAT API 查询网关上已有的启用 TCP 映射，只采用指向本机监听地址和端口的条目。查询最多等待 200 毫秒，配置候选优先，二者合计最多四个。应用只读取映射，路由器配置保持原状。网关未返回映射时仍可使用配置及网卡候选。`dotnet run --project src/RelaxDesk.Host -c Release -- --tcp-mapping-contract` 验证筛选，真实路由器兼容性在跨 NAT 矩阵验收。[Windows UPnP 映射接口](https://learn.microsoft.com/en-us/windows/win32/api/natupnp/nn-natupnp-istaticportmapping)

Viewer 并行尝试 TCP/TLS 和 ICE/QUIC。TCP 探测限时 900 毫秒。首个候选通过证书固定校验后，最多再等 40 毫秒，从已通过校验的 TCP 候选中选取建连耗时最低的连接。已绑定的 QUIC 优先承载视频，Viewer 此时取消直连 TCP 视频探测并保留 Relay 备用流。QUIC 未建立时，已验证的 TCP 连接承载视频，直连失败时使用 Relay。QUIC RTT 用于诊断。密码与设备证明只在获选的控制连接提交。

在 Windows x64 Host 和 Viewer 上用以下命令构建可选的 `juice.dll`。源码固定在 libjuice v1.7.6，构建目录保留上游许可证。可以把输出加入两个应用各自的可执行文件目录，或在启动进程前设置绝对路径。分发时随 DLL 提供上游许可证与对应源码链接。无 DLL、旧版对端、选择仅 TCP 或 UDP 不通时继续使用 Relay。[libjuice 源码与许可证](https://github.com/paullouisageneau/libjuice/tree/9924b454794e00237192c799b7d07d9c7b00af2e)

```powershell
$env:RELAXDESK_ICE_LIBRARY = (& ./scripts/build-ice.ps1 | Select-Object -Last 1)
# 如需公网反射候选，在双方设置实际可达的 STUN 服务。
# $env:RELAXDESK_STUN_HOST = '<你的 STUN 主机>'
# $env:RELAXDESK_STUN_PORT = '3478'
$native = (Resolve-Path build/phase-e-native-streams/Release/RelaxDesk.Native.dll).Path
dotnet build src/RelaxDesk.Host -c Release "-p:RelaxDeskNativePath=$native"
dotnet run --project src/RelaxDesk.Tests -c Release -p:RelaxDeskIceTests=true "-p:RelaxDeskNativePath=$native" -- --relay-host-ice src/RelaxDesk.Host/bin/Release/net11.0-windows/RelaxDesk.Host.dll
```

候选收集最大等待 1 秒。libjuice 报告收集完成时立即交换候选，STUN 未在 650 毫秒内完成时先使用已有候选。提名最大等待 3 秒，QUIC 绑定另有 3 秒上限。提名或绑定失败时使用 Relay 视频。已建立的 UDP 视频失联时切到预先绑定的 Relay 视频流，继续同一授权会话。IPv6、不同 NAT 类型、公网 STUN、网络切换和长时质量需用双机矩阵实测。

已选用直连 TCP 视频的设备 ID 会话遇到传输中断时，Windows 和 Android 使用同一有界恢复策略，按原 Host 指纹和设备证明建立仅重连的 TCP Relay 会话。显式结束和认证失败仍终止重连。合成 Host 回环验证模拟直连故障后的策略选择，并经新的 Relay 会话恢复视频及已授权的业务通道。

### 阶段 E Android 和 QUIC 多流

Android 可选的原生 `librelaxdesk_quic_client.so` 实现现有 Host QUIC DATAGRAM 协议，固定控制通道已验证的 Host 证书，并沿用视频绑定票据。设备 ID 连接另外需要 `libjuice.so` 来选 UDP 视频路径。目录设置可选填 STUN 主机，端口默认 3478。原生组件无法加载或 UDP 不通时使用现有 TCP 路径。视频回退时清空旧传输的排队画面，提交解码前检查恢复代次，并等待可重新初始化解码器的关键帧。 Android 原生库 ABI 3 通过 MsQuic 就绪通知在同一 QUIC 连接上驱动音频可靠流，沿用内层 TLS 和音频附件票据。ABI 1 和 2 仍可承载 QUIC 视频，音频走 TCP/TLS 或设备 ID Relay。

Android 在网络中断后保持原 Host 指纹，按有限次数和总时限重连。每次网络恢复退避期间，新默认网络可用的系统回调会提前唤醒该次重试。原默认网络的登记回调沿用普通退避。已知设备以同一设备密钥认证后，Host 可在同一连接上等待该设备的旧会话自行清理，最长 5 秒。继续接入前仍需检查授权和输入清理状态。诊断日志以 `reconnect_wait` 记录计划等待，以 `reconnect_resume` 记录唤醒来源，以 `admission_reconnect_wait` 记录 Host 等待。

直连 QUIC 会话断线并改用 TCP/TLS 重连时，先通过 TCP/TLS 恢复控制和画面。Host 在发送首帧后等待约 5 秒，再尝试附加 QUIC 视频通道。双方协商支持 QUIC 控制恢复时，在恢复的 QUIC 连接上准备独立可靠流，并用固定 Host 证书和本轮恢复票据绑定。Android 收到有效的 QUIC 恢复帧后才在当前控制流确认就绪。TCP/TLS 上的交接标记为两个方向划定输入和控制消息的顺序边界。QUIC 视频或控制未准备完成时，控制继续走 TCP/TLS。

协商 `quic-control-recovery-v2` 后，Host 在处理输入后确认序号。QUIC 失效时，Host 在备用 TCP/TLS 上报告最后处理的输入序号，Android 按顺序补发此后尚未处理的输入，再发送新输入。回退沿用同一会话的按键状态。UDP 恢复后，同一会话可按同样的认证和就绪流程再次切到 QUIC。对于上一轮已确认就绪的直连恢复路径，Host 回退后约 3 秒发出一次快速探测。若探测失败，后续依次等待 6 秒、12 秒，再以 15 秒为上限。下一次确认恢复成功后重置间隔。

新版原生库在接收首个已验证数据报后提供 MsQuic RTT 和收发计数。统计接口为可选导出，旧版 ABI 1/2 缺少接口时继续使用原有 QUIC 优先策略。共用原生代码的 Linux 回环验证真实 RTT、证书拒绝、关闭及托管互操作，并用旧版 ABI 2 验证缺少统计接口时视频、可靠流及 TCP 回退仍可用。

ARM64 发布构建已重新编译并打包含 RTT 导出的 `librelaxdesk_quic_client.so` 和 `libjuice.so`，确认 APK 内两库的 SHA-256 与构建产物一致。APK 通过 v3 签名检查、`zipalign -c -P 16 4` 及全部 11 个 ARM64 库的 ELF LOAD/RELRO 检查。工具分布在 Windows 和 Linux 时，可在 Windows 检查签名和 ZIP 对齐，再在 Linux 用 `scripts/check-android-apk-pages.py <同一APK> --elf-only` 验证 ELF。ARM64 运行时加载和真实网络仍待实机验收。

Android 默认网络被替换或失去时，仅对已出画且持有验证指纹的会话执行有上限的重连。旧网络迟到的丢失通知和同一次尝试中的重复通知不会发起额外重连。设备 ID 会话在这次恢复中优先走 TCP Relay，继续使用原设备证明和 Host 指纹。Host 明确结束或撤销会话时退出，窗口不会因切网重新请求授权。单次直连 TCP 拨号最多等待 8 秒，超时可在恢复窗口内重试。

在 Linux x64 构建机上安装 Android NDK、CMake、Ninja、Perl 和 Make，设置 `ANDROID_NDK_HOME` 后运行。脚本将固定版本的 MsQuic 和 libjuice 及其许可证准备到 APK 的可选目录。已用官方 NDK r30 生成 AArch64 原生库。可移植适配器已用 Linux MsQuic 验证同 ALPN 的数据报、可靠流读写和 EOF，以及证书替换拒绝，Android x86_64 原生运行已在模拟器验证，ARM64 实机仍待验收。 Linux 上另可运行 `RelaxDesk.Android.Tests --mobile-quic-loopback <原生探针路径> <PEM 证书> <PEM 私钥> <probe.rdm2>`。将由同一源码编译的 `librelaxdesk_quic_client.so` 和 MsQuic 依赖放入动态库搜索路径，该测试会通过移动版 C# 绑定检查真实数据报、视频关键帧分片与重组、Android 解码准入、优先级可靠流和关闭行为。使用 `scripts/generate-android-probe.sh` 生成 AVC 探针文件。 同一探针可用于 `dotnet run --project src/RelaxDesk.Android.Tests -c Release -- src/RelaxDesk.Android/Assets/probe.rdm2 --idle`，覆盖固定证书的 TCP 会话、控制和视频关闭顺序、首帧取消，以及空闲控制心跳。

```bash
bash scripts/build-android-quic.sh arm64-v8a
dotnet build src/RelaxDesk.Android -p:RuntimeIdentifier=android-arm64 -p:SkipProbeAssetCheck=true -p:RelaxDeskMobileNativeDir="$PWD/build/android-native"
```

在 Android API 36 x86_64 模拟器上，使用包含 x86_64 原生库的 APK 和包含 Windows 原生库的 Host Release 构建执行。脚本先确认 QUIC 视频和控制已建立并出画，再关闭模拟器 Wi-Fi，观察系统选中另一个默认网络，恢复 Wi-Fi 并验证同设备以仅重连模式恢复出画。设备 ID 的 TCP Relay 回退由下述 Windows 闭环验证。

使用重编的 x86_64 原生库复测直连入口，首次 Surface 提交时报告 QUIC RTT 1939 微秒。切换默认网络并恢复 Wi-Fi 后，以原设备证明仅重连，重新使用 QUIC 视频和控制，两次首次 Surface 提交相隔约 10.9 秒。该间隔包含切网、恢复 Wi-Fi 和脚本驱动的本地信任决定。

```powershell
python scripts/test-android-emulator.py <x64-APK> --api 36 --serial <模拟器序列号> --adb <adb.exe> --aapt <aapt.exe> --quic-host <RelaxDesk.Host.dll> --switch-network --require-quic-rtt
```

`dotnet run --project src/RelaxDesk.Tests -c Release -- --quic-streams` 用真实证书固定 QUIC 连接测试控制流、Host 附件路由上的内层 TLS 文件流和连接重建。测试对 16 MiB 文件流施加背压，并核对不同类型的外层 QUIC 流不能消耗文件附件票据。上节 `--relay-host` 还验证实际 Relay 文件上传期间的 pong 和出口中断后的 reconnect-only TCP 会话。

Windows Viewer 可在视频的 QUIC 连接上为文件、剪贴板（含反向文件请求）和音频建立独立可靠流。每条流在内层 TLS 中绑定各自的附件票据，先通过已授权的控制通道确认选路，再提交票据。单条流建立失败时使用 TCP/TLS 附件通道，设备 ID 经中转时走 Relay。具备设备证明的自动选路会话可在附件准备完成后把控制切到另一条 QUIC 可靠流。初始认证、审批、ICE 信令和流选择仍通过经固定证书验证的 TCP/TLS 控制通道进行。 支持流优先级的 MsQuic 适配器将控制流排在文件和剪贴板文件流之前，音频和剪贴板信令使用默认优先级。可靠控制流建立失败时继续使用原 TCP 控制。仅视频切到 TCP 时保留仍可用的 QUIC 控制和其他可靠流。QUIC 控制在建立后发生传输故障时，客户端在重连时使用 TCP，设备 ID 连接走既有 Relay。重连沿用 Host 指纹和设备证明并限制为已获信任的设备。 Relay 暂时不可用时按限时策略重试，Relay 拒绝认证或 HTTPS 安全握手失败时停止自动重连。

原生检查暂停同一 QUIC 连接上的文件流读取，同时验证控制 pong 和视频数据报仍能到达。上节 `--relay-host-ice` 还覆盖生产 QUIC 上传和下载各自与控制和视频并发，QUIC 音频及剪贴板，以及建流失败时的 TCP 回退。有 QUIC 控制流时，测试切断 ICE 路径并把实际控制流错误交给 Windows 与 Android 共用的恢复决策，再按照选出的 TCP Relay 路径重建业务附件。默认网络变化和 Host 明确结束会话的处理另做自动化覆盖。 Windows Viewer 的重连生命周期可用 `dotnet run --project src/RelaxDesk.Viewer -c Release -- --quic-recovery-lifecycle` 验证。此项在 WPF 中模拟连接结果，检查保留原设备路由和指纹、改用 TCP、等待忙碌 Host 以及收到明确终止后停止重连。 切断路径前，回环让测试 Host 持有一个键盘键和一个鼠标按钮，并验证 Host 通过正常清理路径在 Relay 重连前将两项状态都释放。测试使用替代输入发送器，不向 Windows 桌面注入。在 Host 和 Viewer 已协商文件续传的配置中，回环还会中断尚在上传的 QUIC 文件，通过同一文件范围和续传票据在 TCP Relay 上从非零偏移继续，并比较完整文件。使用 Relay 控制的会话继续覆盖原会话内的视频回退。

```powershell
./scripts/build-native.ps1 -BuildDirectory build/phase-e-native-streams
$dll = (Resolve-Path build/phase-e-native-streams/Release/RelaxDesk.Native.dll).Path
dotnet run --project src/RelaxDesk.Tests -c Release -p:RelaxDeskIceTests=true "-p:RelaxDeskNativePath=$dll" -- --native-quic-streams
```

## 1. 产品目标与边界
无需账号即可使用设备 ID 连接；保留 IP/域名、LAN、Tailscale/frp 兼容及完全离线模式。官方协调服务与自建服务可选，初期不要求商业账号体系。P2P 不设人为画质/帧率付费限制；中转可配置资源配额，不承诺无限免费流量。以低延迟、真实画面和低端平板稳定 1080p30 为验收目标而非现有能力承诺，不做插帧。保持现有 Windows 会话、UAC、授权边界，不把网络可达等同于桌面可控。

## 2. 当前基础与模块边界
现有控制 TCP/TLS，Windows 视频 TCP/TLS 或 QUIC DATAGRAM，Android 视频 TCP/TLS；文件、富剪贴板、音频为独立绑定 TLS 通道。现有密码、设备私钥证明、证书固定、首次本机批准和单会话授权必须保留。
建议新增平台无关 Transport、Rendezvous、Relay、Server 项目（名称待代码审查）。Host/Viewer 通过传输工厂创建可靠流与可选数据报；业务协议、媒体、输入及本机 Service broker 不依赖协调服务器。服务器 C#/.NET Linux Docker，无 Windows/UI/媒体依赖。Rendezvous 与 Relay 逻辑独立，可单进程部署或分别扩容。SQLite 持久化设备注册，在线状态内存化；不存储远控密码或画面。

## 3. 设备 ID 与身份
服务器分配随机唯一 9 位数字 ID（碰撞重试、容量耗尽时版本化扩展）；命名空间由服务器身份确定。ID 是地址，不是授权，不使用 MAC/CPU/主板序列号。优先复用现有设备密钥机制，若 Host 身份与 Viewer 证明用途不同则明确分离。私钥本地安全保存，注册/重连以随机挑战签名证明持有；服务器记录 ID、公钥、状态，禁止仅凭 ID 覆盖注册。密钥丢失默认重新注册，迁移需原密钥授权或明确恢复流程。证书与 ID/设备公钥绑定需验证；首次连接仍核对可信指纹并本机批准，协调服务器不能替代端到端身份验证。限制枚举、注册、查询、登录及连接请求，日志脱敏。
Host UI 显示 ID、在线状态、复制入口；Viewer 支持 ID/IP/域名，保留用户名和密码。设置支持官方、自建、仅直连，明确服务器身份与连接路径。官方地址未部署前不得硬编码虚假可用服务。

## 4. 协调与中转
Host 主动建立 TLS WebSocket 信令连接，注册、心跳、断线过期；Viewer 查询 ID，双方交换带会话标识和有效期的候选地址。连接票据随机、短期、单次、绑定双方身份、会话、角色和通道；不作为远控授权。服务端不主动访问客户端提供的任意地址。
先实现 TCP 透明中转：两端主动连接 Relay，凭票据配对，双向转发内部端到端 TLS 字节流；外层服务 TLS 不替代内层 Host TLS。独立业务通道沿用现有会话绑定票据，并各自经中转或直连建立，禁止跨会话绑定。中转不解密、不转码；有界缓冲、背压、空闲超时、连接/速率/字节配额、防滥用、取消与清理。中转失败明确报错，不降级明文。文件大流量不得饿死控制流。部署支持配置端口、证书、公开地址、健康检查、指标与数据卷。

## 5. P2P 与统一传输
直连域名拨号会同时考虑 IPv4 和 IPv6。先尝试解析结果中排在前面的地址族，200 ms 内未连通就启动另一地址族。选中首个建立的 TCP 连接后关闭其他尝试，再验证 Host 证书。选中地址用于后续 UDP 探测。设备 ID、ICE 和 Relay 的跨路径排序仍需单独验证。

优先并行探测 LAN、公网 IPv6、可达公网 TCP、UDP ICE/STUN 候选；按实测 RTT/可达性选路，限时后 Relay 回退。UDP 打洞需双方使用实际传输 socket 或经验证的映射复用方式；不能假定独立 STUN socket 的映射可用于 QUIC。优先成熟 ICE 实现，验证 Windows/Android 的 socket、QUIC Streams、DATAGRAM、证书与取消支持；若现有 .NET API 不满足，先做最小技术探针再选原生库或其他可靠 UDP 方案，不自行发明加密协议。
过渡期可采用 UDP 视频 P2P + TCP 控制/其他通道中转，UI 标记混合路径，不能称全 P2P。长期统一 QUIC：可靠独立 streams 承载控制/文件/剪贴板，视频 DATAGRAM 带代次、序号、分片上限及关键帧恢复，音频按实时性评估；保留 TCP/TLS 回退。拥塞控制、优先级、有界队列、MTU、乱序、丢包及公平性必须验证。路径切换采用认证后的重建/迁移，清理输入、丢弃旧代次、恢复关键帧，不重复授权或抢占会话。网络切换及失败退避有限，避免无限重试。

## 6. 性能主线
Windows 与 Android Viewer 的自动画质在 Host 确认缩放能力后同步调整编码分辨率、帧率和码率。档位由目标码率决定，仍沿用持续拥塞降档、较长健康窗口升档和冷却间隔。Windows 会话工具栏和 Android 会话画质设置提供原始、4K、1440p、1080p 和 720p 手动档位，并保存手动设置。未协商缩放时隐藏分辨率选择。Host 在同一桌面代次内以新视频代次切换，首帧为关键帧。软件路径也执行缩放，GPU 路径与硬件资源消耗仍需实机验收。

先测后改：采集、编码、发送、接收、解码、Surface 提交/呈现分别计数与 P50/P95 耗时；区分目标 FPS、真实变化帧、重复帧、API 提交与物理呈现，统计 RTT、码率、丢包、队列、CPU/GPU、内存、温度与连接路径。现有 Android MediaCodec/Surface 路径已见于架构文档，审查是否实际硬件解码、是否有额外复制、颜色转换、分配、队列积压及热降频；不重复实现已存在功能。

Android 管线报告的 `decoder_output_ready` 计量 MediaCodec 输入入队至输出可取的耗时，`surface_submit` 单独计量 `ReleaseOutputBuffer` 的 API 耗时。`scripts/summarize-android-pipeline.py` 分别报告 `decoderInputFps` 和 `surfaceSubmitFps`，旧字段 `outputFps` 保留原含义。物理呈现帧率和延迟仍需按固定负载实测。

`video_read_wait` 记录 Android 每次读取完整视频帧的等待，包含源帧间隔、数据到达及重组。汇总同一会话时，可加 `--host-log <Host stdout>`，同时保留 Host 采集、编码和发送 P50/P95，以及发送帧率、丢帧、CPU 和工作集。Host 会话总计与 Android 选定采样区间各自报告，避免将两端计时相加推算物理呈现延迟。
Host 编码前 GPU 等比降采样，支持原始/4K/1440p/1080p/720p（能力约束），不改变系统分辨率；保留 DPI、旋转、输入映射、代次屏障。扩展现有 video-settings-v2、AutomaticVideoQuality、QuicBitrateController，联合分辨率/FPS/码率，加入滞回、冷却、用户上限、静态按需更新。低延迟队列丢弃过期画面时遵守解码依赖，必要时请求关键帧。先以 H.264 硬件路径为基线；高级编码、真 HDR、无损混合不作为此阶段前置。
目标：在记录型号、SoC、系统、网络、码率、编解码器的低端 Android 平板上，以持续运动 1080p30 固定负载测 10 分钟及 30 分钟热稳定；报告真实帧率、帧间隔、掉帧、资源及尾延迟。目标接近持续真实 30 FPS，未达到则报告瓶颈，不以重复帧/插帧冒充；静态画面不强制 30 FPS。与改造前同条件 LAN、P2P、Relay 对照，记录实际呈现测量局限。

## 7. 实施顺序与退出条件
| 阶段 | 任务 | 退出条件 |
| --- | --- | --- |
| A (P0) | 代码审计、性能基线、Transport 抽象 | 现有 Windows/Android LAN、认证、全部业务通道回归通过；低端平板瓶颈可定位 |
| B (P0) | 设备 ID、注册、心跳、查询、设置 UI | 重启 ID 稳定，冲突/伪造/过期/撤销测试通过；离线直连正常 |
| C (P0) | TCP 透明 Relay、Docker 自建 | 两个独立 NAT 网络通过 ID 完成画面、输入、文件、剪贴板、音频；中转无法读取内层数据 |
| D (P1) | ICE/STUN、UDP 视频 P2P、自动回退 | LAN/IPv6/普通 NAT/CGNAT/UDP 禁用矩阵；记录成功率、耗时和真实路径，不保证全网直连 |
| E (P1) | QUIC 多通道、Android 支持、恢复 | 全业务 P2P 实测，文件并发不阻塞控制，丢包/切网/中转回退不残留输入 |
| F (P0 并行) | GPU 缩放、质量控制、低端设备性能 | 固定负载对照，真实 FPS、延迟、画质和资源报告；未达目标继续定位 |
| G (P1) | 部署、限流、监控、长时验收 | 自建文档、证书更新、重启、并发、配额及故障测试；官方运营容量另行决定 |

每阶段独立提交与测试；先完成 A，再推进 B/C，F 可并行，不一次性重写协议。自动化覆盖不能替代真实跨网及硬件测试。测试包括旧版本兼容、错误密码、证书替换、票据重放、ID 抢占、恶意中转、断线/取消、文件并发及长时资源泄漏。禁止明文回退和关闭证书验证。

### 分阶段验收记录

软件实现和可运行自动化按下表核对。最终回归通过完整 `RelaxDesk.Tests`、Windows 原生 ICE/QUIC 会话和流优先级、142 项画质检查，以及 Android 托管测试。容器、APK 与模拟器的单独验收见各阶段。物理网络、部署饱和容量和硬件性能测试列入后置矩阵。

| 阶段 | 自动化或现有测试证据 | 后续验收 |
| --- | --- | --- |
| A | `RelaxDesk.Tests` 的会话准入、替代传输和附件检查，Android 媒体、首帧与会话契约。Windows 双机 IP 直连已完成基本业务验证，见下节 | Android 实机 LAN、Windows 双向传输及低端平板基线 |
| B | `--device-directory` 的 HTTPS/SQLite 注册、冲突、伪造、过期、撤销及重启检查，Windows 设置和查询界面契约 | 双机连接入口和离线直连操作回归 |
| C | `--relay-container` 强制全部业务经独立容器，校验内层证书、视频、输入、文件、剪贴板和音频 | 在两个独立 NAT 网络上复验全部业务 |
| D | `--loopback-relay` 验证候选校验与同类 TCP 候选排序，`--relay-host-ice` 验证本机 IPv6 ICE 提名和数据报转发、STUN 反射地址及超时回退 | 公网 IPv6、普通 NAT、CGNAT、禁用 UDP 与真实网关映射矩阵，记录成功率和选路耗时 |
| E | `--relay-host-ice` 的文件并发、控制延迟、输入释放及 Relay 续传，Android 模拟器切网重连和 Linux 移动 QUIC 回环 | 双机丢包和切网、Android ARM64、全业务 P2P |
| F | `--video-settings` 的 142 项画质与自适应检查，Android 的 28 项画质契约，合成 Host 缩放出画与桌面尺寸保持 | 真实 GPU、固定负载 10/30 分钟热稳定、LAN/P2P/Relay 对照和物理呈现 |
| G | HTTPS/WSS 并发、配额、超时、重启与证书更换，独立 Linux Relay 容器完成设备 ID 全业务中转和 106 轮两分钟负载 | 按实际部署环境测量饱和容量 |

### 本机自动化复测（2026-12-01）

从 `b8d84e8` 构建 Release 测试、Host 和 Windows 原生组件，使用固定版本的 libjuice。完整 `RelaxDesk.Tests` 通过，程序报告 15,614 项协议、访问控制、TLS 和本地化集成检查。独立运行的设备目录 37 项、Relay 回环 27 项、Windows 画质 142 项和 Android 托管 225 项也通过。各命令覆盖有重叠，数量分别记录。

`--native-quic-streams` 复验同一 MsQuic 连接内阻塞文件流时控制 pong 和视频数据报仍可到达。`--relay-host-ice` 复验本机 IPv6 ICE、STUN、设备 ID 全业务、QUIC 控制和文件并发、链路失效后释放输入、经 TCP Relay 从 131,072 字节处续传，以及 ICE 超时回退。`--quic-recovery-lifecycle` 复验 Viewer 保留指纹进行 TCP Relay 恢复、忙碌重试和 Host 主动终止。HostShell 和 Viewer 的设备目录界面契约均通过。

`--relay-soak 120` 完成 107 轮并发建连、传输和断开，在 120.4 秒内转发 112,303,018 字节（910.9 KiB/s），关停后活跃隧道归零。最后一次采样为工作集 111.4 MiB、专用内存 47.6 MiB、711 个句柄、累计 CPU 时间 13.98 秒。以上均为本机测试，此轮未复跑独立 Linux 容器。

同日以 `dotnet publish` 的产物在 Windows 上启动独立 Kestrel 进程，使用回环 HTTPS、临时 SQLite 库和由测试客户端显式信任的一次性自签证书。沿用 `--relay-container` 测试入口强制业务走 WSS，设备 ID、批准、内层 TLS、画面、输入、文件、剪贴板、音频、断开及路由失效后恢复均通过。测试结束后停止进程并移除临时私钥文件。公网监听和真实跨网验收另行进行。

### Windows Server 试部署（2026-12-01）

将 `b8d84e8` 的独立发布包部署到 Windows Server，通过启用开机触发的 `RelaxDesk Rendezvous` 计划任务以 LocalService 运行。应用和持久 SQLite 数据分别位于 `C:/ProgramData/RelaxDeskRendezvous/app` 和 `C:/ProgramData/RelaxDeskRendezvous/data`。Kestrel 在 8443/TCP 提供 HTTPS，使用匹配服务域名的试测自签证书。Windows 已添加限定为 dotnet 与该 TCP 端口的入站规则。上游放行后，从服务器外直连 HTTPS，证书和域名校验通过，`/healthz` 与 `/v1/directory` 均返回 HTTP 200。

公网 WSS 烟测将同一台测试机上的合成 Host 和客户端都接到独立 Windows Server Relay。设备 ID、审批、内层 TLS、视频帧、合成输入、音频数据和剪贴板文件通告通过。1 MiB 上传期间多次出现 WSS/TCP 重置（Winsock 10054），持续读取视频复测时上传最多确认 704 KiB。64 KiB 上传按字节校验通过，上传期间收到 19 帧且控制 pong 在一秒内返回。随后画质切换验证再次在等待视频时遇到重置。Host 日志记录媒体发送取消，底层原因尚未确定。公网全通道稳定性、故障重连和两端位于独立 NAT 的实机验收仍待完成。

### Ubuntu Server 公网验收（2026-12-01）

[测试服务器配置示例](../../packaging/relay/servers.example.json)记录了 Ubuntu 和 Windows 两台 Relay 的 HTTPS 地址与目录 UUID。可将 `origin` 和 `serverId` 分别填入 Host 或 Viewer 的「设备目录」设置。使用测试自签证书时，先通过可信渠道核对该服务器的证书指纹。

`b8d84e8` 的 Linux x64 自包含发布包在 Ubuntu 26.04.1 LTS 上通过 `relaxdesk-relay.service` 运行。服务使用专用低权限账户并启用开机启动，SQLite 位于 `/var/lib/relaxdesk-relay/relay.db`。服务器以包含公网 IP SAN 的试测自签证书提供 8443/TCP HTTPS。外部测试客户端显式信任所核对证书，`/healthz` 和 `/v1/directory` 均返回 HTTP 200。

两轮公网 WSS 烟测使用同一台 Windows 测试机上的合成 Host 和客户端，强制经 Ubuntu Relay，验证设备 ID、审批、内层 TLS、视频、合成输入、音频数据、剪贴板文件通告、画质切换及模拟路由丢失后的重新连接。64 KiB 与 1 MiB 上传均按字节校验通过，上传期间分别读取 30 和 51 帧视频，控制 pong 均在一秒内返回。两轮正常断开。真实双机独立 NAT、P2P 和长时容量保留在后置矩阵。

#### 双机跨网实测（机主确认，2026-12-01）

| 检查项 | 结果 |
| --- | --- |
| 设备 ID 经 Ubuntu Relay 连接与远程控制 | 通过。机主在实机上确认可经中转操作 Host。 |
| P2P 直连 | 本次环境中未建立。具体 NAT 类型、候选和失败原因尚未采集，结论限于本次测试环境。 |
| 剪贴板、文件、音频及断开 | 本次机主反馈未提供这些项目的验收结果。 |

### Windows 双机 LAN 实测（2026-12-01）

Windows Viewer Release（`b8d84e8`）以「自动」模式按 IP 直连正式安装的 Windows Host（`g761cfe2`）。Host 本地批准后共享物理桌面。Viewer 显示视频走 QUIC/UDP，控制走 TCP/TLS。首个成功会话分辨率为 2560×1440，会话建立后 1.466 秒收到首帧，连接信息显示最近一次控制往返小于 1 ms。这是单次 LAN 采样。

| 检查项 | 实测结果 |
| --- | --- |
| 审批与证书 | 首个连接尝试约 60 秒后结束，重试获准并出画。成功会话结束后，通过独立 TLS 握手核对 Host 的 SHA-256 指纹，与机主提供的值一致。 |
| 鼠标与键盘 | 鼠标打开空白记事本标签页，键入字符在 Host 画面中出现。 |
| 文本剪贴板 | Host 复制测试文本，Viewer 本机粘贴后内容一致。 |
| 文件 | Viewer 向 Host 的 Downloads 传送 38 字节测试文件，在 Host 打开后内容一致。 |
| 系统音频 | 单独重连补测。Host 播放测试音，Viewer 默认 WASAPI 输出端测得非静音信号，现场确认扬声器可听到测试音。 |
| 断开 | 两次成功会话均由 Viewer 主动断开。 |

本条覆盖 Windows 双机 IP 直连。设备 ID、ICE/STUN 打洞、跨 NAT Relay、QUIC 控制和反向文件及文本剪贴板传输保留在对应验收项。

### 后置实机矩阵

- 双机设备 ID 模式已确认可经 Ubuntu Relay 远程控制。补齐分项审批、画面、键鼠、文件、剪贴板、音频及断开的验收记录。补测 LAN 的文件及文本剪贴板反向传输，检查关闭目录后仍能按 IP 连接，记录客户端、Host 及构建版本。
- 依次使用公网 IPv6、普通 NAT、CGNAT 和禁用 UDP 的网络。每次记录候选、最终视频与控制路径、首帧时间、回退原因和能否完成会话。普通 NAT 另验证真实路由器的已有 UPnP 映射。跨 NAT 两机分别接入独立网络。
- 在有文件传输和按键按住的会话里切换网络，记录恢复时间、是否复用原设备身份、文件校验值及输入释放。Windows 检查全部已授予业务。Android ARM64 检查原生库加载、视频、控制、音频和 TCP Relay 恢复。
- 以同一低端 ARM64 平板、Host、持续运动 1080p30 工作负载，对照 LAN、P2P 和 Relay 的 10 分钟及 30 分钟记录。保存两端诊断和资源采样，并用独立呈现测量工具核对物理帧率及延迟。
- 在计划部署的硬件和链路上逐步提高真实并发和业务流量，记录资源曲线、控制尾延迟和故障恢复，确定服务容量。

## 8. 既有 issue 整合
本设计吸收 #5 GPU 传输分辨率、#6 动态配置与预设、#7 性能统计、#11 自适应质量；其完整验收要求仍有效（尤其旧端兼容、输入映射、画质预设及弱网滞回）。#13 仅吸收网络恢复部分，完整刷新与快捷键仍独立。#18 仅吸收硬件路径诊断，HEVC/AV1 和呈现同步仍独立。#4 Windows 会话恢复、#8 DPI/旋转、#9 HDR 回归及其他独立功能保留；不因设计文档合并而宣称功能完成。被整合事项可作为本路线子任务追踪，待实际实现验收再关闭。
