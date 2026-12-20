# Android 自动画质、控制尾延迟与上传窗口复测

2026-12-20，RelaxDesk 起点 `0e19c385`，最终产品逻辑 `e46aa077`，测试工具 `58dd43df`，更新远端后 main 仍为 `e8c29ded`。RelaxNetLab 使用 `b41b2d7`。环境为 Windows x64、.NET 11、Linux N90 私有网络命名空间、Samsung SM-X510 Android 16。网关与 Windows 之间为 Tailscale 直连。沿用[上一轮路径和证书校验方法](NETLAB-QOS.md)，本次增加 IP 包头抓取和真机 LAN 入口。

## 链路上限与验收更正

复核时，Tailscale 到 RelaxNetLab 网关的直连 IPv6 端点经 Windows 的“以太网”接口路由。`Get-NetAdapter` 显示 Realtek PCIe 2.5GbE Family Controller 的 TransmitLinkSpeed 和 ReceiveLinkSpeed 均为 100,000,000 bit/s。网卡型号和隧道虚拟接口速率均不能用于推算可用带宽。原始轮次没有逐轮记录物理协商速率。

下表和 CSV 的 Mbps 列表示 Linux netem 每方向配置的上限。六个配置都执行了，但没有验证六种独立的实际带宽。100 Mbps 配置受物理端口和隧道开销约束。500 Mbps 配置在百兆链路上只能作放宽整形上限的对照，**真实 500 Mbps 验收未执行**。撤回原报告按 500 Mbps 计算的 13% 利用率。最终 64.993 Mbps 是应用有效吞吐，约等于百兆端口线速的 65.0%，无法据此推算实际可用带宽利用率，或认定剩余差距由应用造成。20 MiB/s 文件上限约为 167.8 Mbps，超过当前物理口速率，本轮也未验证该上限。

## 结论和数据

- [六种限速配置的文件窗口与链路参照](netlab2-matrix.csv) 共 80 行，包含三轮基线、三轮中间版本、三轮计时器修复、三轮最终版、单独串行复验以及两个 TCP 参照。全部通过 Linux netem。两端在同一台 Windows 上，数据真实经过另一台 Linux 的隔离链路。
- [会话样本](netlab2-sessions.csv) 含控制采样、失败、回退和设备轮次。[包头统计](netlab2-segments.csv) 按 trace 和流关联，未捕获文件、密码或画面内容。[实机周期样本](netlab2-device.csv) 来自 QA 包独立进程，不能从稀疏日志推算 Android 控制 P95。
- Windows 合成桌面与 Android 使用 Host 端 BBR 选项。TCP 仍由各段系统协议栈控制。部分测量与构建、独立测试批次共用网卡，底座时延不稳定，后续加跑了独占网关测试。没有在报告中丢弃高延迟的已完成轮次。netem 的 1% 为随机丢包，前后没有逐包重放同一损伤序列。

## 包头如何定位瓶颈

抓取位置为 N90 内部、仅有 lo 的私有命名空间。Linux AF_PACKET 接收 qdisc 后的 IPv4 包，按内核时间戳记录。每条记录为网络字节序 `!QBBHHHIIB`，依次是纳秒、源地址末字节、协议、源端口、目标端口、负载长度、TCP 序号、ACK、标志。UDP 的最后三项为零。每轮 8 MiB 硬上限，截断或抓取丢弃视为失败。另取两端 TCP_INFO 的累计重传。方向 .0 为 Viewer 上行，.1 为 Host 下行，前缀为配对通道。TCP_INFO 缺失留空。captureToAckP95 是已交付数据被观察到至反向累计 ACK 的时间，包含延迟 ACK、乱序和重传影响，不能视作应用 RTT。Linux 回环会聚合大段，原始序号仅用于按连接分析。

1. 旧测试端请求系统音频，未协商 Opus，也没有消费音频。1 Mbps Direct 超时样本 `6c88eb711ca7435a9afdc58c8f2d6829` 下行视频约 1.72 MB，音频约 1.58 MB，最大内核数据段达 65483 字节。此时空载控制已受挤压。新测试端使用已有的 128 kbps Opus 协商和 OpusAudioStream 校验，保留旧模式作对照。真实 Android 原本就会在支持时协商 Opus。
2. 5 Mbps Relay 旧样本 `d4e44c92e1b742e9b1c2ad84855888a7` 中，2 号控制流上下行分别记录 4、5 次重传，4 号文件流有独立确认。应用控制排队 P95 仅 0.138 ms，带载 RTT P95 达 283.99 ms。控制流自己的丢包和 TCP 有序交付都会产生长尾。不能从被动 ACK 时间将每个尖峰唯一归因于某次重传。
3. 在相同的固定画质和 Opus 下，Direct TCP 高频上行控制段常见载荷从 467 降到 58 字节，Relay 从 497 降到 86 字节。仅对建立后的高频包省略默认值。没有拆开协议帧，也未更换 TLS、认证或文件协议。
4. 高带宽下，原先视频与文件共用的统计周期会推迟 ACK 提速。上行改成收到确认才结算，最短 200 ms。另做 6 秒、每秒最高 20 MiB 的单连接纯 TCP 参照，100、500 Mbps 档分别为 52.790、58.324 Mbps。文件窗口在其他轮次可高于这个值，说明链路随时间变化。参照值不代表稳定物理上限，不能用它计算精确利用率。

## 六种整形配置前后对照

运行 `--qos-window`。双 TCP 共享上行，单向 4 ms，不额外随机丢包，每次 24 个空载 ping、64 个带载预热、96 个带载计量，间隔 15 ms。文件侧运行 FileDataProtocol、累计确认和 FileTransferWindow。表中取每档三轮的中位数。额外 RTT 先在每轮用带载 P95 减空载 P95，再取中位数。base1 为改动前，final 为粗粒度计时器修复前版本，solo-matrix 为其独占网关复验，release 为修复后版本。此模式没有视频和磁盘，也没有在控制回显上增加 TCP 探测。文件实际写入与哈希另由会话验证。

|限速 Mbps|上传 base1 → release Mbps|额外 RTT base1 → release ms|release 三轮额外 RTT ms|
|---:|---:|---:|---|
|1|0.735 → 0.707|56.53 → 9.47|8.68 / 9.47 / 9.75|
|2|1.541 → 1.587|43.50 → 17.83|18.01 / 17.83 / 15.56|
|5|3.907 → 4.122|27.25 → 8.52|8.52 / 7.22 / 11.76|
|20|13.517 → 16.324|20.40 → 12.44|12.74 / 8.34 / 12.44|
|100|36.875 → 62.683|17.27 → 19.67|34.32 / 19.15 / 19.67|
|500|37.546 → 65.558|19.86 → 22.02|22.02 / 17.07 / 36.05|

100、500 Mbps 吞吐中位数分别提高 70.0% 和 74.6%。两个配置的吞吐中位数分别为 62.683 和 65.558 Mbps，均受同一物理链路限制。1 Mbps 文件吞吐降低 3.8%。release 18 轮的最大控制排队 P95 为 0.054 ms，额外 RTT 有 16 轮不超过 30 ms。两档高速各有一次超标。中间版本 final 部分轮次空载 P95 已达 100–356 ms，例如第三轮 5 Mbps 只有 0.109 Mbps。高速链路利用率仍待验证。

Windows 混合传输回归在 45 秒内仅写入约 2.1 MiB。粗粒度定时器会让实际等待超过块间隔，原令牌桶丢弃了额外时间。补偿仅保留已经过去的时间，额外上限 10 ms。修复后重新通过 10 MiB 移动上传队列，131 个控制样本 P95 为 0.51 ms。窗口测试本身调用 timeBeginPeriod(1)，因此两版窗口数值的差异不能单独归因于定时器修复。

### 最终版三轮

Relay 调整后重新运行同一六档，CSV 中标为 post。此处使用独立的双 TCP 窗口，viaRelay 为 false。两次测量的调度行为相同，可以观察真实链路波动。

|限速 Mbps|上传 base1 → post Mbps|额外 RTT base1 → post ms|post 三轮额外 RTT ms|
|---:|---:|---:|---|
|1|0.735 → 0.700|56.53 → 10.41|10.17 / 16.07 / 10.41|
|2|1.541 → 1.581|43.50 → 14.00|16.48 / 10.76 / 14.00|
|5|3.907 → 4.144|27.25 → 10.62|10.19 / 10.87 / 10.62|
|20|13.517 → 16.363|20.40 → 9.41|9.41 / 8.86 / 10.17|
|100|36.875 → 60.996|17.27 → 33.49|43.74 / 33.49 / 19.74|
|500|37.546 → 64.993|19.86 → 22.11|22.11 / 13.04 / 28.17|

最终 18 轮应用排队 P95 最高 0.057 ms。额外 RTT 有 16/18 轮达标，100 Mbps 两轮超标，中位数也超标。100 和 500 Mbps 整形配置下上传较各自基线增加 65.4% 和 73.1%。两组均为百兆物理链路上的对照，16/18 仅统计已执行的测试轮次，不能作为 500 Mbps 实际链路达标的证据。1 Mbps 吞吐下降 4.8%。

## Direct TCP 与 Relay 长尾

完整会话为单向 10 ms、每方向 1% 丢包。2 Mbps Direct TCP 上传 256 KiB，5 Mbps Relay WSS 上传 1 MiB。保留视频、音频与控制，验证起止路径、持续收帧和 Host 最终文件内容。短文件每轮带载样本不等，最近秩 P95 对少数重传很敏感。所有数值均为毫秒。

|阶段|2 Mbps 带载 P95 中位数|2 Mbps 额外 P95 中位数|5 Mbps 带载 P95 中位数|5 Mbps 额外 P95 中位数|
|---|---:|---:|---:|---:|
|reference，改动前，固定画质|88.75|42.29|47.04|−206.77|
|control，调度和紧凑控制包，固定画质|59.72|20.29|55.42|7.21|
|solo，自动画质，未加尾包探测|264.13|228.28|82.06|49.02|
|probe，自动画质，启用尾包探测|56.65|20.60|41.16|2.59|
|release-probe，增加计时补偿|69.64|20.24|63.44|36.17|

release-probe 的 Direct 三轮额外值为 −26.52、20.24、29.92，Relay 为 36.17、2.02、60.82。后者最高延迟轮次 cb6bdea0 的控制流上下行有 4、5 次重传，文件上行有 4 次重传。控制流下行 captureToAckP95 达 78.18 ms，控制应用排队 P95 仅为 0.045 ms。

每格三轮，不跨画质模式计算单一加速倍数。reference 的 Relay 空载两次超过 250 ms，负差值不能解读为上传降低时延。solo 和 probe 连续串行运行，使用相同自动画质控制器。probe 的 Direct 三轮额外值为 20.60、15.81、23.88，Relay 为 10.69、−210.03、2.59。Relay 第二轮空载 P95 达 252.71 ms。六轮最大应用排队 P95 为 0.071 ms。probe 的上传中位数分别为 1.144、2.132 Mbps。更早 compact 组中一轮 Relay 未完成，保留在 CSV。

探测使用新序号发送一个普通 ping，绝不以辅助回复替换原始回复。测试端在等待原请求时执行，Android 则把探测交给同一控制写队列，并在发送前核实原请求仍未完成。只覆盖近期上传、前台、TCP 控制且队列无积压的情况。它依赖 TCP 如何处理后续段和 ACK，不能保证消除 TCP 的重传超时。Windows 测试端通过 SessionClient 驱动，未将这些数字标成 WPF 或平板端到端输入延迟。

### 低速 Relay 和最终复验

relay-paced 将前台 Relay 正常提速从翻倍改为每次加一半，同时修正测试端在收到异步状态或上一条辅助 pong 时意外跳过探测的问题。五轮中四轮完成，额外 RTT P95 中位数为 15.54 ms。一轮空载 60.95 ms，之后连续三次输出 16 KiB/s 的最低预算，最终超时。最终版仅对前台、低于或等于 128 KiB/s 的 Relay 将 RTT 降速条件改为连续三次。队列积压仍立即触发。Direct 使用相同的测试端修正。后两组各五轮均完成，表中每行给出全部五轮额外 RTT 和绝对值中位数。

|最终版|额外 RTT P95 各轮 ms|额外中位数 ms|带载 P95 中位数 ms|最大排队 P95 ms|上传中位数 Mbps|
|---|---|---:|---:|---:|---:|
|2 Mbps direct-repeat|37.41 / 9.57 / 33.56 / 23.99 / 14.82|23.99|70.74|0.066|1.146|
|5 Mbps relay-guard|−212.93 / −45.49 / 32.34 / 6.77 / 10.59|6.77|45.17|0.101|2.567|

2 Mbps Direct 3/5 轮达标，5 Mbps Relay 4/5 轮达标。Relay 前两轮的空载 P95 为 253.12 和 90.66 ms。单看后三轮，额外 RTT 中位数为 10.59 ms。solo 是自动画质下未启用尾包探测的中间对照，与 reference 的改动前固定设置分开报告。样本规模小，不能据此保证任何一条路径稳定达标。

### 1 Mbps 完整会话

auto-all 用实际 SessionClient 和 AndroidVideoSettings 在 Windows 跑四种通道组合，各一次，均有 Opus 和 H.264。每轮上传 256 KiB 并验证内容。四轮都收到 Host 第 2 代设置确认，从 512 kbps、10 fps 降到 256 kbps、5 fps。与前面双 TCP 文件窗口的测量条件不同。

|路径|上传 Mbps|空载 P95 ms|带载 P95 ms|额外 P95 ms|
|---|---:|---:|---:|---:|
|Direct TCP|0.313|278.60|88.46|−190.14|
|Direct QUIC|0.558|87.89|70.23|−17.66|
|P2P QUIC|0.611|84.12|103.96|19.85|
|Relay WSS|0.593|81.89|117.97|36.08|

其中 1 Mbps Relay 超标。改动前相同 Opus、固定画质的 Direct TCP 三轮中位数为上传 0.112 Mbps、带载 P95 86.91 ms。自动降档后单轮吞吐更高，带载延迟并未同步下降。

## 平板原生 QUIC

ARM64 Release 独立包 `com.relaxdesk.viewer.sessionqa`，沿用[已记录的原生库与许可证来源](ANDROID-BACKGROUND-UPLOAD.md)。平板在 LAN 上直接连接受限网关，ADB 仅用于安装、操作与读取测试日志。没有 adb reverse，UDP 数据报从平板经私有 netem 和 Tailscale 转到回环合成 Host。Windows 测试后端只连接本机 49327 TCP 和 48200 UDP。使用临时密码、固定证书、设备身份与 Host 审批。两端在网关之外的物理路径也会贡献延迟。

|实机轮次|1 Mbps，r4|20 Mbps，r5|
|---|---:|---:|
|单向延迟 / 每方向随机丢包|10 ms / 1%|10 ms / 1%|
|连接后首帧呈现 ms|298|289|
|首帧 QUIC RTT ms|38.975|30.335|
|上行通过 / 丢弃|880 / 8|2917 / 30|
|下行通过 / 丢弃|1291 / 17|3066 / 39|
|上传文件|96 KiB|2 MiB|
|SHA-256 和任务完成|一致|一致|

两个会话均由 Exynos MediaCodec 解码 H.264，1640×640。日志确认 transport=UDP、control_transport=QUIC、file_quic=True，11 个周期样本的三个路径均为 DirectQuic。1 Mbps 在第 2 代自动降到 100 kbps、5 fps。文件选择器切换期间观测到约 3 秒视频间隔，没有将这段时间当作连续播放。20 Mbps 使用保守启动，在短测期间没有记录上调，快速链路画质恢复仍需长测。两文件 SHA-256 分别为 `3a3ed164e42500a1c5b2d0093f0a813d27dc50d038f330cc100a7e70ece2e6e4` 与 `5647f05ec18958947d32874eeb788fa396a05d0bab7c1b71f112ceb7e9b31eee`。

早期 8 Mbps 初始报价在 1 Mbps 网关上约 3.6 秒后视频回退 TCP。收紧启动后仍见一次 UDP 建链超时和一次控制转为 TCP，后者在探测升到 1.024 Mbps 后出现约 244–251 ms 的 RTT。增加丢包下的慢升档后获得上表结果。网关到期会主动断开，结束后的读写错误与测试中途回退分开记录。r4/r5 后新增的尾包探测仅在 TCP 控制启用，没有用该增量包跑平板 TCP。

加入计时补偿和 TCP 探测后的独立包再次在 1 Mbps、单向 10 ms、每方向 1% 丢包下实测。device-release/result 首帧在连接后 415 ms 呈现，QUIC RTT 40.501 ms。96 KiB 文件上传完成，SHA-256 与 r4 相同。5 个日志样本的三条路径均为 DirectQuic，最后一次累计接收 200 帧、不完整 17 帧、修复 0，接收队列丢弃 0。这轮延迟较小，未观察到 Host 代次变更，不能用它证明每次都会降至 100 kbps。

最终版 device-release/retest 在相同条件下，首帧 297 ms，QUIC RTT 37.224 ms。连接后约 25 秒请求 256 kbps、5 fps，Host 接受第 2 代设置并在 378.79 ms 应用到关键帧。六个周期样本的控制、视频、文件均为 DirectQuic，最后累计 228 帧、9 帧不完整、队列丢弃 0。96 KiB 文件哈希一致。[设备和 Host 事件](netlab2-events.csv) 保留首次呈现、码率协商和文件摘要。已停止测试 Host，卸载平板独立 QA 包并清理测试样本和转储。

## 回归和复现

- Windows Release 构建 Host、Viewer 和测试端，Android Release arm64 独立包签名构建通过。最终版核心检查 30,998 项通过，Android 测试包括 114 项视频设置与 23 项后台契约。TCP、UDP 媒体、自动切换、移动队列及持久化上传回归在计时补偿后通过，覆盖 0、17、4,194,311 字节和 524,288 字节处恢复。最后的 Relay 专用调整另运行了核心、Android 和路径测试。
- 使用[上轮构建参数及网关准备步骤](NETLAB-QOS.md) 和 RelaxNetLab 版本 `b41b2d7`。先定义 Windows 测试机的 Tailscale IPv4 地址变量 `$peer`。Windows 测试端构建需设置 `-p:RelaxDeskIceTests=true` 并提供原生库。以下命令从仓库根目录运行，输出目录使用新的空目录。

正式验收前先用 `tailscale ping` 确认直连端点，使用 `Find-NetRoute -RemoteIPAddress <实际端点IP>` 和 `Get-NetAdapter` 记录物理出口与双向协商速率。真实 500 Mbps 验收需更换到具备足够余量的链路，并在同一路径实测无整形、无应用限速的持续基准吞吐超过 500 Mbps。现有 capacity.py 保留 20 MiB/s 限速，不能用于证明该前提。前提不满足时保留配置对照，单独标注物理受限。

```powershell
$env:RD_LAB_CAPTURE = "artifacts/repeat/trace"
New-Item -ItemType Directory -Force $env:RD_LAB_CAPTURE
$env:RELAXDESK_ICE_LIBRARY = "$PWD/build/ice-libjuice-windows/juice.dll"
$env:RELAXDESK_QUIC_VIDEO_CC = "bbr"
$env:RD_LAB_VIDEO = "auto"
$matrix = "src/RelaxDesk.Android.Tests/bin/Release/net11.0/RelaxDesk.Android.Tests.dll"
foreach ($round in 1..3) {
    foreach ($rate in 1,2,5,20,100,500) {
        & ./scripts/netlab/run.ps1 -Peer $peer -Rate $rate -Delay 4 -Loss 0 -Command @("dotnet",$matrix,"--qos-window") |
            Tee-Object -Append artifacts/repeat/matrix.log
    }
}
foreach ($round in 1..5) {
    & ./scripts/netlab/paths.ps1 -Peer $peer -Rates 2 -Modes Direct | Tee-Object -Append artifacts/repeat/sessions.log
    & ./scripts/netlab/paths.ps1 -Peer $peer -Rates 5 -Modes Relay | Tee-Object -Append artifacts/repeat/sessions.log
}
& ./scripts/netlab/paths.ps1 -Peer $peer -Rates 1 | Tee-Object -Append artifacts/repeat/sessions.log
python scripts/netlab/analyze.py artifacts/repeat/sessions.log $env:RD_LAB_CAPTURE
python scripts/netlab/analyze.py --verify artifacts/qos2/netlab-capture.zip
```

本地归档 `artifacts/qos2/netlab-capture.zip` 含 161 个仅保留字段的包头文件、通道对应表与 5 份 CSV，未纳入 Git。SHA-256 为 `29f1345f2592b490426aa3f4a2bd57ef9fb86860c9cbe1247d320c4c17148b99`。离线复算 1,147 条流摘要全部与 CSV 一致。应用层时间取自独立日志，无法仅靠包头复原。

使用独立测试平板复验时，Windows 侧准备已审批的临时测试帐户和独立文件目录，设置 `RELAXDESK_QUIC_PORT_RANGE=48200`，用 Host 的 `--shell --file-root <目录> 127.0.0.1 49327 test-audio` 模式加载临时验证器。按项目的原生打包说明安装独立 QA 包，启用诊断和自动画质。将 RD_LAB_LAN 和 RD_LAB_TABLET 分别设为同一受信任私有 /24 内网关和平板的 IPv4。执行以下命令后在 31 秒内从指定平板连接网关的 48200，核验证书，批准会话，使用系统选择器上传预先核对过 SHA-256 的文件。

```powershell
& ./scripts/netlab/run.ps1 -Peer $peer -Rate 1 -Delay 10 -Loss 1 -Port 48358 -Command @("python","scripts/netlab/mobile.py")
```

检查 RelaxDesk、RelaxDeskContinuity 及 Host 日志中每条路径、代次、首次呈现和最终文件摘要。网关关闭后停止测试 Host，清理独立应用、样本和环境变量。本轮只对 Android Direct QUIC 做了实机复验。P2P 和 Relay 的移动端、公网 NAT、持续大文件、锁屏与 DataSync 超时场景仍需按[原验收清单](ANDROID-BACKGROUND-UPLOAD.md)单独验证。报告只统计列出的正式批次和可定位问题的试验，不将调试阶段的解码错误或超时算作通过。
