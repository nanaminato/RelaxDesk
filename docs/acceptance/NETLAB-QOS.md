# RelaxNetLab 弱网与 QUIC 复测

后续抓包、自动画质与 Android 原生 QUIC 实测见[第二轮报告](NETLAB-ADAPTIVE.md)。复核时 Windows 实际出口协商速率为 100 Mbps。本文的 500 Mbps 仅为整形配置，真实 500 Mbps 链路尚未验证。

2026-12-20，在 RelaxDesk `1f6ef849` 的基础上开发，性能调整为 `0a2dfd19`，测试工具为 `cdf9c048`。配套 RelaxNetLab `b2c3d1e` 从 `cfeb89d` 派生。Windows x64、.NET 11、SM-X510 Android 16。历史基线和仍需专用设备完成的项目见[首次验收](ANDROID-BACKGROUND-UPLOAD.md)。

## 可复核范围

- 旧网关地址已分配给 Windows，SSH 主机密钥校验失败。保留已知密钥，改用已配置的 Tailscale 第二个地址。RelaxNetLab HTTPS 和隔离网关 baseline 通过。没有替换密钥、改路由、全局限速或关闭证书校验。
- [测试入口](../../scripts/netlab/run.ps1) 通过已验证的 SSH 加载 RelaxNetLab 的 `packet.py` 和本仓库的配对测试代码。受限 systemd 单元的管理进程创建只有 lo 的网络命名空间，配置两个方向的 Linux tc netem。外侧进程降权到 UID 65534，只绑定指定 Tailscale 地址，限制单一来源地址和每轮独立 192 位随机令牌。仅在固定 socket 对间转发，无外部目标选择。单轮 36 秒，子进程限时 34 秒，Host 测试逻辑限时 28 秒。退出读取双向计数，确认移除 qdisc 并结束命名空间。500 Mbps 仅在本测试显式开启，常规 N90 参数上限仍为 100。
- 数据实际跨越 Windows 与 Linux 两台机器。两条外侧连接通过配对的内侧 TCP 或 UDP socket 传输。控制、文件和视频按独立连接或同一 QUIC 连接的真实关系共用每方向的 96 包队列。TCP 分段、缓冲和重传发生在各段，不能外推为单一端到端 TCP 拥塞窗口。标称限速是每方向的上限，丢包率按两个方向分别随机施加，实际 RTT 还包含两次跨机往返、代理和调度耗时。Linux lo 的分段聚合也会影响计数和排队。
- 完整会话使用同一台 Windows 上的真实 Host 进程、合成桌面、SessionClient 和本地 HTTPS/WSS 目录服务。Direct TCP 在握手前转入网关。Direct QUIC 的初始 TCP 和加密 UDP 分别经网关。P2P 的加密 UDP 在 Viewer 与 libjuice 回环端点之间经网关，真实 ICE 建链，ICE 候选探测本身没有整形。Relay 的 Viewer 到 WSS 服务器段经网关，Host 到服务器段本地运行。三类路径均保留设备签名、密码、证书固定和 Host 审批。没有公网 NAT 穿透、多区域 Relay 或蜂窝链路的结果。
- 分别在建链和上传结束检查视频、控制、文件三项路径和持久化上传能力。使用随机文件和 SHA-256，Host 提交后逐字节核对，要求上传期间有视频和控制样本。中途切换后又切回的情况未做持续审计。测试只测会话层写入，未计入触摸采集、渲染和显示时延。
- [路径 CSV](netlab-paths.csv)、[双 TCP CSV](netlab-bandwidth.csv)、[QUIC CSV](netlab-quic.csv) 是各轮汇总。保留失败记录和网关收发、丢包、结束时排队计数，空白表示没有样本。每条完整记录均有 `packetCleanup=true`。首次启动的端口冲突、缺少本机库和临时输出目录下证书导入失败均未产生有效路径流量，重新构建并分配不同端口后复测。部分批次、构建或回归并行，仍共享底层物理网卡。低速测试期间 Tailscale 直连网关的 6 个 ICMP RTT 为 45–57 ms，平均 51 ms，未注入丢包的测试也观察到较高空载延迟。不能把配置 RTT 当作空载实测值。

## 64 KiB 关键帧退化

固定每 100 ms 请求一帧，50 帧，每帧 65536 字节随机内容并标记为 H.264 关键帧。预算 1187 或 1196 字节，约 56–57 个数据分片。上限保持 248 个待处理视频数据报。发送遇到反压时实际完成 50 次写入可能超过 5 秒，最后一次写入后再接收 300 ms。只有校验正确的已交付帧参与 P95，漏帧另计。探针不解码视频。

20 Mbps、单向 10 ms、双向各 1% 随机丢包。每个网关批次先测关闭修复再测开启修复，两个子测试共用的网关统计在 CSV 中重复展示，不能重复求和。算法编号由 MsQuic 实际设置读取，0 为 CUBIC，1 为 BBR。

|顺序|Host 算法|关闭修复交付|开启修复交付|开启修复交付 P95 ms|开启修复写入 P95 ms|修复分片|
|---|---|---:|---:|---:|---:|---:|
|1|BBR|31/50|49/50|108.70|0.14|20|
|2|CUBIC|28/50|46/50|1373.50|324.34|27|
|3|CUBIC|23/50|46/50|1162.20|308.18|18|
|4|BBR|24/50|50/50|107.65|0.13|29|

所有组的本机接收队列丢弃均为 0。XOR 分组修复显著减少了因缺片而无法交付的帧。开启修复后，CUBIC 写入 P95 仍超过三个帧间隔。相同发送上限下改变 Host 拥塞算法后，提交积压和交付延迟同时下降。证据支持发送端反压是主要因素之一，不能据此排除无线链路抖动或归因到某一个拥塞窗口事件。真实 Viewer 原先就能协商修复，仅打开探针的修复选项不能作为本次优化收益。

无注入丢包的对照中，开启修复的 CUBIC 为 48/50、55.05 ms，BBR 为 50/50、62.07 ms。另一次无注入丢包的 CUBIC 探针中途失败，未计为完整批次。本机独立的每第 100 个加密 UDP 包丢弃测试中，关闭修复的 CUBIC 为 21/50、1117.31 ms，开启修复后为 47/50、1162.51 ms，BBR 加修复为 50/50、62.11 ms。无损延迟存在回退，BBR 仍使用预览 API，保持显式选用。客户端上传方向和线协议保持不变。

## 完整会话

网关单向 10 ms、双向各 1% 丢包。Windows Host 进程启用 BBR 选项，路径测试未单独读取每个连接的算法编号。先取 24 个空载控制 ping，再在上传期间持续发 ping，每次收到 pong 后等待 15 ms。排队指写入 OutgoingControlQueue 前到 BandwidthCoordinator 实际调用写入前。RTT 从队列取出到收到匹配的 pong。按最近秩计算 P95。下表每格为带载 RTT P95（ms）与文件有效吞吐（Mbps）。单次样本小，负的 P95 差值通常反映空载尖峰，不表示上传使网络加速。

|Mbps|Direct TCP|Direct QUIC|P2P QUIC|Relay WSS|
|---:|---:|---:|---:|---:|
|1，低码率|61.95 / 0.206|91.92 / 0.366|88.91 / 0.364|87.43 / 0.241|
|2|109.47 / 1.243|65.52 / 0.205|76.01 / 0.467|79.44 / 0.693|
|5|47.52 / 2.395|46.19 / 2.667|49.46 / 2.791|266.78 / 2.112|
|20|28.11 / 2.573|28.16 / 2.562|28.53 / 2.898|29.14 / 2.692|
|100|28.78 / 3.140|28.60 / 2.889|33.80 / 2.861|25.36 / 2.552|
|500|27.32 / 2.950|29.53 / 3.266|38.79 / 1.994|29.75 / 2.821|

33 轮中 28 轮完成校验，4 轮超时，1 轮意外回退。1、2 Mbps 上传 256 KiB，其余上传 1 MiB。初始预算只有 512 KiB/s，这些短文件不能用来估计稳态利用率。标准请求为 10 fps、512 kbps。1 Mbps 下四个标准用例均在 28 秒内未完成，表中该行使用单独指定的低码率请求 5 fps、144 kbps、最高 720p。Direct QUIC 低码率首轮视频回退 TCP，控制与文件仍走 QUIC，按失败计，表中是随后重试。四条低码率成功路径空载 P95 仍达 529.89–947.05 ms。低码率由测试显式请求，尚无自动切换效果的证据。

- 20 Mbps 时，四条路径带载 RTT P95 范围为 28.11–29.14 ms，额外 RTT P95 范围为 −24.59 至 +1.57 ms。所有完成校验的路径样本中，单轮应用层控制排队 P95 最高 0.076 ms。
- 2 Mbps Direct TCP 的额外 RTT P95 三轮分别为 47.23、10.30、60.94 ms，5 Mbps Relay 分别为 233.05、239.81、19.61 ms。每组三轮有两轮超标。观测到短队列与长 RTT 并存，不能通过调低本地队列上限消除底层传输延迟。没有包级跟踪可将某个尖峰确定归因于某个丢包。
- 排查中早期 1 MiB 用例有多次超时。测试进程增加持续排空 Host 标准输出，消除管道阻塞干扰。一轮 P2P 在 974258 字节时仍受最低预算限制。调度器改为连续两次高 RTT 才下调，控制队列积压仍即时触发。复测的 20 Mbps P2P 成功，不能将全部差异归因于单次改动。

## 双 TCP 与文件窗口

网关模式下关闭旧应用层 Shape 与人工 RTT。两条 TCP 分别用于 64 字节控制回显和连续文件流量。Windows 测试进程临时申请 1 ms 定时精度，退出时归还。空载 24 次、带载预热 64 次、测量 96 次，逐次间隔 15 ms。使用接收字节计算有效吞吐，测量末尾包括排空。raw 模式发送无文件窗口的连续字节，window 模式复用 FileDataProtocol 块、累计确认和 FileTransferWindow，最后按批次边界排空。两者都不含视频、磁盘和 TLS，完整会话结果见上表。

下表为 window 模式的额外 RTT P95（ms）与吞吐（Mbps）。第一组 1、2、5 Mbps 遇到网关基础 RTT 抬升，保留首测并附独立复测。

|Mbps|配置 RTT 8 ms、0%|8 ms、0% 复测|配置 RTT 60 ms、1%|
|---:|---:|---:|---:|
|1|−236.66 / 0.092|4.62 / 0.696|47.49 / 0.647|
|2|−239.60 / 0.097|14.36 / 1.604|59.33 / 1.414|
|5|222.88 / 0.110|78.31 / 4.205|−0.88 / 2.911|
|20|23.66 / 16.261|未复测|19.65 / 9.090|
|100|12.86 / 36.547|未复测|17.13 / 22.638|
|500|37.37 / 42.591|未复测|273.34 / 27.164|

窗口组应用层排队 P95 最高 0.023 ms。5 Mbps 在基础链路恢复后仍可见额外 RTT 升高，500 Mbps 有损档带载 RTT P95 为 343.37 ms。两者需要进一步抓取各段 TCP 的重传时刻和实际队列长度。

原始连续字节测试中，1 Mbps 两档出现超时，60 ms / 1% 再次超时。其余速率 8 ms / 0% 的吞吐从 1.551 到 42.751 Mbps，60 ms / 1% 为 1.574 到 55.492 Mbps。1% 时 500 Mbps 的额外 RTT P95 为 114.15 ms。未在所有档位实现 30 ms 目标，也未证实高带宽稳态利用率。报告中的 500 Mbps 代表网关上限，不能当作文件传输能力。

## Android 真机

在已授权 SM-X510 上安装独立签名 Release 包 `com.relaxdesk.viewer.sessionqa`，沿用[此前验收的原生库来源](ANDROID-BACKGROUND-UPLOAD.md)。无线 ADB reverse 将设备的 48200 映射至 Windows 仅回环监听的 49328，再通过配对网关到 49327 合成 Host。通过系统文件选择器提交零填充文件。所有成功样本均观察到 UDP 建链失败后选用 TCP/TLS，实际视频为 H.264。应用自带的业务包没有被覆盖。结束后卸载测试包，移除转发、样本和临时 UI 转储。

|阶段|网关|观测|
|---|---|---|
|收紧突发量与增长后|5 Mbps，单向 10 ms，各 1% 丢包|选择 4 MiB 后确认上传进度，按 Home，约 5 秒后从桌面启动。PID 前后均为 14107，独立任务页显示 4.00/4.00 MiB 已完成。双向计数 1664/1280，丢弃 14/16|
|加入连续 RTT 判定后|20 Mbps，单向 10 ms，各 1% 丢包|首轮到期后 UI 显示正在重连。新网关就绪后重新接入相同 Host，2 MiB 文件在按 Home 前已完成。返回时 PID 保持 16889。上传轮双向计数 3820/4015，丢弃 44/35|

设备与 Host 的 SHA-256 均匹配。4 MiB 为 `bb9f8df61474d25e71fa00722318cd387396ca1736605e1248821cc0de3d3af8`，2 MiB 为 `5647f05ec18958947d32874eeb788fa396a05d0bab7c1b71f112ceb7e9b31eee`。本次未采集 Android 端逐 ping 样本。第二轮不作为中途断点恢复的证据。


## 执行方法和回归

需要具备隔离测试权限的 Linux 网关、已核对的 SSH 主机密钥、RelaxNetLab 私有配置（第二个地址为网关的 Tailscale IPv4）、Paramiko、Windows 原生依赖和项目已有的 libjuice。测试只在已信任的 RelaxNetLab 工作树上运行，网关会使用该目录中的 packet.py 创建隔离网络。避免在有其他测试占用端口时启动。脚本遇到空流量、缺失清理确认、文件不一致或检查时路径不符会失败。下列命令从 RelaxDesk 根目录运行，填写本机的 Tailscale IPv4。低码率和标准用例各自独立。完整批次会继续运行失败项之后的测试，最后报告未完成项。

```powershell
$peer = (tailscale ip -4).Trim()
$lab = 'D:/RelaxNetLab'
$native = "$PWD/build/native-roles/Release/RelaxDesk.Native.dll"
$env:RELAXDESK_ICE_LIBRARY = "$PWD/build/ice-libjuice-windows/juice.dll"
cmake --build build/native-roles --config Release --target RelaxDesk.Native
dotnet build src/RelaxDesk.Host -c Release -p:RelaxDeskNativePath=$native
dotnet build src/RelaxDesk.Tests -c Release -p:RelaxDeskIceTests=true -p:RelaxDeskNativePath=$native
dotnet build src/RelaxDesk.Smoke -c Release -p:RelaxDeskNativePath=$native
dotnet build src/RelaxDesk.Android.Tests -c Release
$smoke = 'src/RelaxDesk.Smoke/bin/Release/net11.0-windows/RelaxDesk.Smoke.dll'
$matrix = 'src/RelaxDesk.Android.Tests/bin/Release/net11.0/RelaxDesk.Android.Tests.dll'
try {
    foreach ($cc in 'bbr','cubic','cubic','bbr') {
        $env:RELAXDESK_QUIC_VIDEO_CC = $cc
        & ./scripts/netlab/run.ps1 -Peer $peer -Lab $lab -Rate 20 -Delay 10 -Loss 1 -Command @('dotnet',$smoke,'--quic-large-frames',$native)
    }
    $env:RELAXDESK_QUIC_VIDEO_CC = 'bbr'
    & ./scripts/netlab/paths.ps1 -Peer $peer -Lab $lab
} finally {
    Remove-Item Env:RELAXDESK_QUIC_VIDEO_CC -ErrorAction SilentlyContinue
}
```

```powershell
try {
    $env:RELAXDESK_QUIC_VIDEO_CC = 'bbr'
    $env:RD_LAB_VIDEO = 'low'
    & ./scripts/netlab/paths.ps1 -Peer $peer -Lab $lab -Rates 1
} finally {
    Remove-Item Env:RD_LAB_VIDEO,Env:RELAXDESK_QUIC_VIDEO_CC -ErrorAction SilentlyContinue
}
foreach ($r in 1,2,5,20,100,500) {
    foreach ($loss in 0,1) {
        $delay = if ($loss) {30} else {4}
        & ./scripts/netlab/run.ps1 -Peer $peer -Lab $lab -Rate $r -Delay $delay -Loss $loss -Command @('dotnet',$matrix,'--qos-window')
    }
}
```

改用 `--qos-matrix` 可测 raw。没有网关变量时该命令仍运行旧应用层模型。使用 `--quic-large-frames` 而不通过网关时运行本机每 100 包丢 1 包的对照。测试进程未设置 BBR 时以实际 cc 字段为准。编译 Android 验收包沿用[原生依赖和独立包步骤](ANDROID-BACKGROUND-UPLOAD.md)。真机复测时仅在测试设备上建立 `adb reverse --no-rebind tcp:48200 tcp:49328`，准备回环 49327 上的合成 Host、临时密码和空目录。把 run.ps1 的 Command 改为 dotnet、Windows 测试 DLL 和 `--netlab-android` 三个参数。等待 Android gateway ready 后从设备连接 127.0.0.1 的 48200，核对身份并审批。32 秒内通过系统选择器上传样本，切后台再返回，到期后检查重连，核对两端哈希。移除本轮 48200 映射和独立测试包。此代理只处理 TCP。

已执行原生 Release、Windows Host、桌面 Viewer、Windows 测试进程、Smoke、Android arm64 独立包及 Android.Tests 构建。Android.Tests 的后台所有权、优先级与取消检查共 17 项，新增单个 RTT 尖峰、连续 RTT 和控制深度判定。Windows 测试入口的 `--weak-network-recovery` 通过 286 项，`--core` 汇报 30991 项协议、访问与媒体检查。Smoke 的 `--file-transfer`、`--file-transfer-udp`、`--file-transfer-auto`、`--mobile-uploads`、`--durable-upload ... small` 均返回成功。小文件组含 0、17、4194311 字节，最后一个在 524288 字节处恢复。

## 未完成的验收

- 没有通过全部性能门槛。首次标准 1 Mbps 会话未完成，低码率也出现过视频回退。后续应在稳定有线底座上，先抓取空载与加载后的 TCP 重传和 QUIC 统计，核查 Relay 的多个 TCP 段与无线排队，再对照自动画质策略和后台暂停。不能从上述短测推断长期剩余带宽利用率。
- 尚缺每个速率与路径三轮各 60 秒以上的独占前台和后台采样、150 ms RTT 与 3% 丢包的完整交叉矩阵。当前 N90 限制单向 60 ms、单轮合计 40 秒，长测需要独立受控的持续测试方案。
- 真机尚缺原生 UDP、跨 NAT 的 ICE、远端 Relay、Wi-Fi 与蜂窝切换、系统回收与 DataSync 超时等复验。原始验收清单列明操作与恢复方式。未在本轮网关链路重跑 1 GiB 和超过 4 GiB 的传输，未将早期其他环境结果计入。
