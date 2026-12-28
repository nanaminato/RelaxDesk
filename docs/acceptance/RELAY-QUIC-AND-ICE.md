# IPv6 路径和 QUIC 视频中转验收

截至 2026-12-28，Windows 回环、Android 模拟器、ARM64 平板和 Linux 隔离网关均有实验数据。实机已验证 IPv6 直连视频。**跨网、完整桌面会话与弱网发布门槛仍待验证。服务端默认关闭 UDP。** 没有发布镜像或修改现有部署。

## 构建和复跑

基线 adc51b19。先做 [ICE 双端对照](ICE-FAMILY-EXPERIMENT.md)（7adac108、39504117），然后做 [P0.1 会话关联](QUIC-RELAY-ASSOCIATION.md)（c5a75e5e）和 [P0.2 原始转发](QUIC-RELAY-DATAGRAMS.md)（62073a23）。P1 为 b0c75153，P2/P3 为 4a4eb1f1，P4 包含回复丢失重试、Host 断连回收、外层族确认和本记录。P0.1 的管道存活检查在后续阶段扩展为按序号登记和释放本代代理，Grant 始终留在原进程。

| 组件 | 本次版本 |
| --- | --- |
| Windows x64 | Intel Core Ultra 7 265K，.NET SDK 11.0.100，MSVC 19.51，Schannel，Windows MsQuic |
| Host、HostShell、WPF Viewer、Rendezvous、Android Viewer | 同一源码树 Release，Hello 版本 6，必填 `addressFamilyPreference`，回退 v3。旧端需一起升级 |
| libjuice | v1.7.6，9924b454794e00237192c799b7d07d9c7b00af2e，补丁 SHA-256 239e4ef61535388f4cf1ac9446804c5f56c467f9a3c0376757ab85a4caaea095 |
| Android | net11.0-android37.0，NDK 30.0.16248370，MsQuic v2.5.13（30622042eb5f81371a07c545f2240ef0ed309172）及锁定 QuicTLS 子模块，arm64-v8a 和 x86_64 |

登录前的已批准设备查询 `approved-candidates-request-v2` 也必须在端到端 TLS 内携带当前会话的 `addressFamilyPreference`。缺失或拼写错误时 Host 在发出挑战前拒绝。查询仍验证设备签名和批准状态，Viewer 仍校验证书并复查候选。IPv4 映射地址先归一为 IPv4，再去重、剔除禁止的地址并应用映射候选的 4 个名额。Windows 脚本包含 `--candidate-query-check`、`--loopback-relay` 和经 WSS 查询的 `--relay-host`。

在仓库根目录运行。Windows 脚本在 build 下隔离 Host 和测试副本。若已按上述 P0 文档编好同版原生库，可加 `-ReuseNative`。同一个 bin 目录中的测试进程退出后再重建。

```powershell
./scripts/test-ice-preference.ps1
./scripts/test-relay-quic.ps1 -IncludeNat
$tests = 'src/RelaxDesk.Tests/bin/Release/net11.0-windows/RelaxDesk.Tests.dll'
dotnet $tests --core
$env:DOTNET_TieredCompilation = '0'
1..3 | ForEach-Object { dotnet $tests --relay-udp }
Remove-Item Env:DOTNET_TieredCompilation
```

Android 按[移动端指南](../guides/ANDROID-VIEWER.md)准备 SDK、NDK 和 Opus，在 Bash 设置 ANDROID_NDK_HOME、CMake、Ninja、Perl、make 和 NDK llvm-nm。Windows Git Bash 环境还用到匹配的 MSYS2 Perl 核心模块。构建脚本核验导出并写入 ABI、补丁及工具链摘要。

```bash
export RELAXDESK_ANDROID_STAGE="$PWD/build/relay-android"
./scripts/build-android-quic.sh arm64-v8a
./scripts/build-android-quic.sh x86_64
```

将原有 ARM64 Opus 及通知保留在 build/family-android/arm64-v8a。以下测试跳过合成探针素材检查，使用独立的 x64 测试应用。指定空闲模拟器的 adb transport ID，脚本检查模拟器和包名并在测试后卸载测试应用。

```powershell
New-Item -ItemType Directory -Force build/family-android,build/relay-test-native
Copy-Item build/relay-android/arm64-v8a build/family-android -Recurse -Force
Copy-Item build/relay-android/x86_64 build/relay-test-native -Recurse -Force
dotnet build src/RelaxDesk.Android -c Release -r android-arm64 -p:RelaxDeskRequireIce=true -p:SkipProbeAssetCheck=true "-p:RelaxDeskMobileNativeDir=$pwd/build/family-android"
dotnet build src/RelaxDesk.Android -c Release -r android-x64 -p:RelayProbe=true -p:RelaxDeskRequireIce=true -p:SkipProbeAssetCheck=true "-p:RelaxDeskMobileNativeDir=$pwd/build/relay-test-native"
adb devices -l
./scripts/test-android-relay-headers.ps1 -Transport $emulatorTransport -Native build/quic-relay-native/Release/RelaxDesk.Native.dll -Apk src/RelaxDesk.Android/bin/Release/net11.0-android37.0/android-x64/com.relaxdesk.test.relayheaders-Signed.apk
```

### ARM64 平板复跑

使用已授权、解锁且保持唤醒的测试平板。Windows 与平板都要有可互通的全局 IPv6 地址。按上文准备原生库和 Opus，从 `adb devices -l` 选择目标设备的 transport ID 赋给 `$tabletTransport`。脚本默认加载 `build/ice-libjuice-windows/juice.dll`，可用 `RELAXDESK_ICE_LIBRARY` 指定同版补丁库。关闭其他使用 TCP 49381 的测试。测试临时占用前台，检查独立应用 ID，拒绝覆盖已安装的测试包或已有的 USB 映射。结束时移除本次映射并卸载测试包。

```powershell
dotnet build src/RelaxDesk.Android -c Release -r android-arm64 -p:RelayProbe=true -p:RelaxDeskRequireIce=true -p:SkipProbeAssetCheck=true "-p:RelaxDeskMobileNativeDir=$pwd/build/family-android"
./scripts/test-android-relay-headers.ps1 -Usb -DirectIPv6 -Rounds 30 -Transport $tabletTransport -Native build/quic-relay-native/Release/RelaxDesk.Native.dll -Apk src/RelaxDesk.Android/bin/Release/net11.0-android37.0/android-arm64/com.relaxdesk.test.relayheaders-Signed.apk
```

省略 `-DirectIPv6 -Rounds 30` 可仅运行 USB 测试。独立 APK 仅用于验收，常规 Viewer 构建不传 `RelayProbe`。

## 自动结果

整套脚本以 `-ReuseNative` 运行成功。最后补充的 Host Control 断连、账户限额、转发基准和 Relay 外层地址族断言分别复跑了 `--relay-udp`、`--relay-host-quic-auto` 和 `--relay-host-quic`。移动原生探针在 P2/P3 运行，P4 重新构建 ARM64 并复跑 Android.Tests。

- 核心 36,102 项，另跑 TLS 会话 47 项、画质设置 341 项、回环与连接文件 77 项、QUIC 媒体 47 项。覆盖非法策略、错误版本、截止时间、密钥固定、过期代次、双向旧帧、持续依赖帧与慢速无损帧。Host 监听、候选限额、并发四策略、控制回退和 QUIC 流单独运行。
- ICE 初版比较器的排序与检查顺序脱节。改用每个 agent 的本地优先级。完整双栈软偏好 8/8 选中首选族，首选黑洞 8/8 选中另一族，约 2.1 秒。回环 IPv6 候选互发、证书固定的 QUIC 视频、后台 ICE 切网和绑定失败、WSS 回退、控制和附件回归通过。没有使用候选排序推断公网表现。
- Android.Tests 通过，其中视频恢复 61 项。ARM64 APK 构建通过。x86_64 模拟器和 Windows 测试服务以固定证书验证 WSS 头及去头、HTTPS 双端登记、真实移动 QUIC 握手、双向 64 轮数据报和补丁库加载。未在 ARM64 真机跑完整桌面会话。
- Compose 离线解析验证基础配置仅有 TCP，附加 [UDP 覆盖文件](../../packaging/relay/compose.udp.yaml) 后增加一个 UDP 端口。Docker Desktop Linux 引擎离线，未实跑 Linux 容器。

### 地址族限制回归

修复前，`--candidate-query-check` 复现缺少偏好仍收到挑战，`--loopback-relay` 复现 IPv4 映射地址在进入配额前被丢弃。修复后，两个用例和 `--relay-host` 通过。临时身份测试还验证了未知、撤销及错误签名域的设备无法取得候选。

Viewer 在拨号前筛选解析结果，连接后复查实际远端。Host 在登录和分派附加通道时独立验证，按票据所属会话判断。回环或两端为同一本机地址的 HostShell 桥不受对等地址族限制。Windows 复跑 `--core` 通过 36,135 项，回环检查 87 项，会话准入 92 项。测试包括两种仅用偏好、主机名、IPv4 映射、无匹配时禁止转中转、未确认对端在发送 TLS 数据前关闭，以及错误来源不能占用通道。合成 AAAA 按本机观察到的 IPv6 分类，未经过真实 NAT64 网关。

`--relay-host-quic-auto` 使用空 ICE 描述模拟仅 IPv6 时无候选，Windows 在 IPv4 中转上完成两次 WSS → QUIC → WSS。确认后的偏好始终为仅 IPv6。主动回退 26.5 ms，端口重映射后回退 484.7 ms，每轮并发上传 262144 B 并校验内容。控制与输入保持可用。这是单次回环数据。`--relay-host-ice` 另测了真实 libjuice 双端、迟到 STUN、提名失败与后台恢复。

ARM64 Release 构建与 Android.Tests 通过，覆盖五种语言中的 39 个会话消息 ID，含地址冲突和没有匹配地址。此次未在平板重新安装应用。

### ARM64 实机直连与中转

2026-12-28 在 Android API 36 平板与 Windows x64 上测试。独立 APK 的 SHA-256 为 `39F3AD0022C92484CD5B737D47AAF0A445F8AC5E39AA22A248489576BD3CB89E`。测试结束后复查独立包和 49381 映射已移除，原 Viewer 包仍在。早期 USB 调试有一次在登记后超时，之后将探针工作移出 UI 线程，保持设备解锁复测通过，无法单独归因于休眠或线程调度。

**IPv6 直连**使用 USB 上固定证书的 WSS 交换信令。每轮重建 ICE 和 QUIC，双端使用 IPv6Only，关闭 STUN 服务器，只交换 2000::/3 范围内的 host 候选。两端要求实际提名的远端为 IPv6。媒体走设备间的网络接口。Windows 用 DatagramVideoChannel 发送 16 帧 160×90 的变化图案，平板用 DeflateBgra 解码并通过 QUIC 回传像素 SHA-256，Windows 逐帧比对后才确认成功。

30/30 轮在 10 秒内得到首帧，480/480 帧一致。平板报告 30 次 v6 prflx，应用数据报预算 1187、1196、1200 字节分别出现 20、3、7 次。从平板发起每轮信令至首帧解码，按最近秩取 P50 为 311 ms、P95 为 727 ms。按执行顺序的毫秒值如下。

```text
959 693 235 248 235 277 692 237 272 691
681 699 718 274 254 275 237 691 691 700
278 681 717 306 724 298 727 311 312 260
```

计时不含桌面登录、人工审批、显示提交或输入。未做外层抓包、跨运营商验证或旧版交替对照。四种偏好的 Android 本地回环收发检查另计，不作为双栈竞争证据。

**中转**使用同一独立 APK 验证 WSS 头、去头回退、HTTPS 登记、原生 QUIC 附着、64 次 1199 字节双向回显和 16 帧像素校验。ADB reverse 仅传 TCP，平板到 Windows 的外层数据报通过[测试专用 WebSocket 适配器](../../src/RelaxDesk.Tests/Rendezvous/UsbDatagramHop.cs)逐包传输，两端各自使用本地 UDP。该结果不证明公网 UDP 中转可达，也不能用来估计无线链路丢包或时延。

### 视频切换

`ice_nomination` 在初次连接和后台恢复时都记录本次提名的 `elapsed_ms`。恢复后的 `video_path` 沿用对应的 `attempt`。回退时的 `first_frame_ms` 从 Viewer 发起本次回退请求计至确认新的可解码帧。Host 主动切回时，Viewer 只能从观察到备用流恢复开始计时，数值可能为 0。未成为活动路径的候选失败时不发布新路径。这个本端计时不包含检测黑洞前的等待，不能替代下表的故障注入计时。

复跑 `--quic-media` 47 项通过。`--relay-background-ice-network-change` 注入 Host 侧切网后，第 1 次提名失败，第 2 次提名耗时 252 ms，选中远端 IPv6 host。TCP 视频在冷却期间持续可用。`--relay-background-ice-quic-failure` 中提名耗时 69 ms，随后故意令 QUIC 附着失败，原 TCP 视频和业务通道保持可用。两次均为测试注入。

Windows 合成桌面子进程、真实 WSS/HTTPS 和 Windows MsQuic，外层 IPv4 回环。每个单元取最近一次专项运行的单个样本。计时从测试注入到 Viewer 收到可作为解码起点且序号更新的 WSS 帧，不包含显示提交。测试在切换时上传 262144 字节并逐字节核对，保持相同控制及备用视频流，验证键鼠与其他附件未随中转视频迁移。

| 路由 | v3 主动回退 | 撤销活动映射，保留 WSS | QUIC 应用预算 |
| --- | --- | --- | --- |
| Auto，先处理空 ICE 描述 | 序号 2，21.0 ms | 序号 3，479.0 ms | 1199 B |
| RelayOnly | 序号 1，15.2 ms | 序号 2，480.5 ms | 1199 B |

脱敏摘录来自不同测试。其中 ICE 提名成功后注入 QUIC 绑定失败，备用 TCP 和业务通道保持可用。

```text
ice_gather result=ready host=5 srflx=0 ipv4=3 ipv6=2 elapsed_ms=6 attempt=1 gen=0
ice_selected remote_family=v6 remote_type=host attempt=1 gen=0
ice_nomination result=nominated attempt=1 gen=0
ice_fallback reason=quic_failed attempt=1 gen=0
PASS an unsuccessful background ICE attempt leaves TCP video and business channels active
PASS empty ICE answered before Relay registration
PASS WSS -> Relay QUIC -> WSS sequence=3 budget=1199 mapping_cut=True fallback_ms=475.8 upload=262144
PASS Relay control and input preserved through video-only recovery
PASS lost ticket and confirmation replies, one active pair
PASS Host Control abort retires active pair before proxy disposal
PASS mobile QUIC budget=1199 exchanges=64
PASS WSS headers and stripped fallback
PASS patched ICE runtime
```

### 回环 UDP 端口转换和单侧注册失败

在 ae1e8f66 修复后运行 `./scripts/test-relay-quic.ps1 -ReuseNative -IncludeNat`，完整脚本退出码为 0。修复前，候选首帧读取失败会让 Viewer 在第 50 帧之后返回第 49 帧。新增回归要求丢掉第 49 帧和依赖帧 51，等待第 52 帧关键帧，回退消息对应失败候选且没有切换到未成功的路径。

[RelayNat](../../src/RelaxDesk.Tests/Rendezvous/RelayNat.cs) 通过真实 UDP socket 分离客户端和 Relay 看到的源端口。测试保持应用端点、WSS、网络事件及服务端映射不变，在首轮 QUIC 正常出帧后更换出站端口，原端口继续接收回包。单向试验只改变一个方向。Relay 未向新的未注册来源回复。每次都先收到新的 WSS 起始帧，再用新序号、两次新挑战和新端点恢复 QUIC。每轮同时上传并校验 256 KiB 文件，切换后在原 Control 上验证应答。关闭后 Broker 返回零登记。

| 命令开关 | Host / Viewer 新源包数 | 旧端口收到的包 | 触发至可解码 WSS 帧 |
| --- | ---: | ---: | ---: |
| `--relay-nat-host` | 58 / 0 | 2 | 511.6 ms |
| `--relay-nat-viewer` | 0 / 23 | 56 | 502.4 ms |
| `--relay-nat-both` | 55 / 2 | 0 | 515.0 ms |

`--relay-nat-blocked` 在首次尝试只允许首个来源的登记，丢弃另一侧共 10 份注册数据报。失败返回用时 4322.2 ms，期间 WSS 收到 130 帧。下一次 offer 放行后以序号 2 升级成功。每个开关都接收同版 Host DLL 路径。数据各为一次脚本实测，不能代表公网 NAT、静止桌面或单向弱网分位数。

### 网络提示与绑定失效

在 `--relay-nat-both` 中扣住双方的 UDP 挑战回复，向 Viewer 连续发出两次网络变化提示。修复前在此处稳定出现 `QUIC Relay did not attach`。现在由本次登记保存原始本地地址与固定中转目标，Viewer 在合并变化通知后、Host 代理在收到地址变化时检查。用临时 UDP socket 绑定同一来源并连接同一目标，不发送数据。只有明确的地址或路由失效才取消对应尝试。这个检查不能证明网络一定通，实际丢包仍由 QUIC 与媒体进度检测。

复跑时登记、附着后等待首帧、已切换三个阶段收到无害提示，未打断中转。随后真实双向端口转换触发 WSS 恢复并重新附着。`--relay-udp` 在 HTTPS 已经返回成功、客户端尚未接纳时注入来源失效，确认撤销双方登记、拒绝迟到确认、新一代不受旧回调影响。活动代理失效也只停止该代理。`--quic-media` 分别在首帧和活动期取消路径，严格核对回退请求只发一次、代次匹配和 WSS 起始帧。地址失效使用测试注入，没有变更系统网卡或模拟蜂窝网络。

### 静止桌面

`dotnet $tests --relay-nat-idle build/relay-win-host/RelaxDesk.Host.dll`（也可用整套脚本的 `-IncludeNat`）使用现有 test-video-settings-static 合成桌面。首帧后没有持续视频流，Control 每隔 4.25 秒收发一次 Ping。观测 17030 ms 无视频帧，超过原生 QUIC 空闲超时和中转尝试总预算。请求刷新后 31 ms 收到同一条 QUIC 上更新的关键帧。

再确认 2500 ms 无帧，双侧同时换端口，不通知应用、不主动请求刷新。Host 和 Viewer 分别从新源发送 9 和 7 包，旧端口收到 0 包，2776.8 ms 后从备用 WSS 读到可解码起始帧。第二代两端重新通过挑战并传输 QUIC，主动回退用时 22.4 ms。两轮各核对 256 KiB 文件、原控制连接和帧序，最终四类登记计数为零。以上是一次 Windows 回环实验，时间只到读出可解码帧。

### 端点冲突和资源

同一来源 IP、不同端口，1/32/128 组各随机替换约半数连接 10 轮。全部撤销后，Grant、Ticket、端点和账户计数均为 0。模拟时钟推进 3 小时后仍可用存活 Control 领票。重复挑战、单侧取消、确认丢失、超额、共享账户与全局包限、撤销、地址规范化与 IPv6 scope 检查通过。

用真实 Broker、虚拟时钟和测试侧冷却判断，在 A 发送时启动撤销，确认原发送只交给原目标。释放后分别在第 0、1、6、31 秒让 B 申请同一来源键，等待冷却结束才重新完成双方注册。旧清理不会删除 B。每次 B 接管之后注入一份代表 A 的 100 B 数据，测试回调检查实际目标和额度。

| 模拟保护期 | 需要等待 | 最大额外等待 | 接管后迟到包走 B | 计费 |
| --- | --- | --- | --- | --- |
| 0 s | 0/4 | 0 s | 4/4，400 B | B |
| 5 s | 2/4 | 5 s | 4/4，400 B | B |
| 30 s | 3/4 | 30 s | 4/4，400 B | B |

这是对接管后最坏情况的构造，不能估计公网迟到概率、QUIC 拒收数、业务误收率或 WSS 恢复 P95。没有在产品增加冷却开关。转发层要求逐包身份或严格代次隔离时不得启用。

单线程 Broker 测试复用端点和 1232 B 数组，预热 65536 次，每轮 1048576 次查表、限额和目标检查，关闭分层编译。模型时钟每对 8 包推进一秒。下表取三个进程各列中位数。进程 CPU 计时分辨率有限，工作集包含测试框架。没有 socket I/O、加密和跨机负载，数据仅用于复查热路径。

| 配对数 | 调用/秒 | 耗时 ms | 进程 CPU ms | 线程分配 B | 工作集 B |
| --- | ---: | ---: | ---: | ---: | ---: |
| 1 | 18,992,605 | 55.2 | 46.9 | 0 | 50,864,128 |
| 32 | 15,766,804 | 66.5 | 62.5 | 0 | 55,209,984 |
| 128 | 15,705,027 | 66.8 | 62.5 | 0 | 67,698,688 |

### 实际套接字负载

用 `dotnet $tests --relay-udp-load` 单独复跑。此项已加入 `test-relay-quic.ps1`。首次未分批时，同一回环来源在 32 组建连阶段触发 HTTP 429。保留生产限流，改为每批最多 56 个 HTTP 请求，批间等待 1100 ms。同一进程内直接创建 Host 和会话，之后经真实 WSS Control 获取双方 Grant，由 HTTPS 和 UDP 完成登记。每组保持全部控制连接，同时保留所有 UDP 代理，释放代理后用原 Control 再登记一次。

每轮每对用不同的随机载荷，逐次变更序号，双向校验 16 次，每个数据报 1232 B。最多同时发起 8 对回显。计时仅覆盖回显，CPU 为整个测试进程的累计处理器时间差，工作集在回显结束时采样。每轮检查代理后台任务已成功结束，票据和端点归零，断开后另查 Grant 和账户计数归零。没有测量长期泄漏、系统池中缓冲区占用或 128 路同时满速传输，也未包含 QUIC 编解码。

第二次运行到 128 对的第二轮领票时，服务端拒绝了授权。测试程序只保留了控制连接，没有挂起读取来处理 WebSocket 保活。补上双端持续读取和存活检查后，各档两轮均通过。下表对应同一次完整运行，计时器分辨率可导致短采样 CPU 显示 0。

| 在线配对 | 每轮包数 | 两轮耗时 ms | 两轮进程 CPU ms | 两轮工作集 B |
| ---: | ---: | ---: | ---: | ---: |
| 1 | 32 | 7.9 / 4.4 | 0.0 / 0.0 | 99,590,144 / 101,449,728 |
| 32 | 1024 | 24.2 / 24.3 | 250.0 / 93.8 | 126,377,984 / 130,670,592 |
| 128 | 4096 | 121.9 / 120.8 | 1000.0 / 906.2 | 165,142,528 / 179,671,040 |

### Windows 回环视频对照

可用 `./scripts/test-relay-quic.ps1 -ReuseNative -IncludeNat -CompareMedia`。脚本在独立进程交替运行 `--relay-sample-wss` 和 `--relay-sample-quic` 各三次。若只复测此项，使用同一轮构建的测试和 Host 目录，各自保留同版原生 DLL。

```powershell
$staging = Get-ChildItem build -Directory -Filter 'relay-run-*' |
    Sort-Object LastWriteTime -Descending | Select-Object -First 1
./scripts/compare-relay-media.ps1 -Tests "$($staging.FullName)/Tests/RelaxDesk.Tests.dll" -HostDll "$($staging.FullName)/Host/RelaxDesk.Host.dll"
```

结果在 `build/relay-comparison-日期-进程号/samples.jsonl`，原始进程输出仅留本地。两组启用同一台 Rendezvous 的 UDP 配置、相同中转限额并指定 RelayOnly。WSS 组要求 Tcp 且服务端 UDP 转发字节为零。QUIC 组要求 Auto、WSS 起播后实际切换、解码并确认 QUIC 帧。均保持 WSS Control。首次连接使用相同的测试认证和审批流程。

[测量代码](../../src/RelaxDesk.Tests/Rendezvous/RelaySample.cs)对合成的移动矩形逐帧解码，再按序号重建图案核对全部像素。首帧从发送批准指令至解码完成，帧龄从合成帧元数据的 QPC 取样到解码完成。Host 和 Viewer 共享同机单调时钟。冻结累计超过 250 ms 的完整相邻解码间隔。每隔 6 帧发送合成指针输入和 Ping，控制往返取发送输入到同序 Ping 的 Pong，不包含物理输入执行、合成画面反馈或显示提交。分位数取最近秩。WSS 和 UDP 转发字节取服务端两种转发计数器在连接至采样结束期间的增量，包含其他 WSS 通道和 QUIC 握手，不含外层网络头。

2026-12-28，Windows x64 同机回环，1640×640，DeflateBgra，目标 30 fps，每轮 180 个源帧、30 组输入与 Ping。每组交替三轮，除合计解码数外，各列取三次运行指标的中位数。见[逐次记录与缺帧序号](RELAY-MEDIA-LOOPBACK.csv)。首帧和升级均从批准起算。

| 运行组 | 视频 | 解码帧合计 | 首帧 ms | 升级 ms | 有效 fps | 帧龄 P95 / P99 ms | 控制往返 P95 ms |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |
| original | WSS | 540/540 | 204.26 | — | 29.78 | 3.20 / 12.04 | 1.98 |
| original | WSS → QUIC | 517/540 | 206.81 | 341.97 | 26.62 | 245.81 / 291.55 | 5.48 |
| repeat | WSS | 540/540 | 162.98 | — | 29.78 | 2.92 / 10.45 | 1.66 |
| repeat | WSS → QUIC | 540/540 | 166.26 | 307.02 | 29.72 | 17.62 / 18.72 | 2.10 |

单帧压缩负载平均约 74 kB。原 Windows UDP 默认接收队列为 64 KiB，QUIC 三轮分别丢弃 6、9、8 个未完成重组的帧。仅将 Windows 客户端代理接收视频的一侧（Host 内侧、Viewer 外侧）缓冲下限提高至 256 KiB，每个代理上限增量为本机默认值下的 192 KiB。没有改变 UDP 包长、转发头、服务端额度、反向队列、系统配置或 Android 代码路径。

第一次调整后试跑（trial）前两组均完整解码，第三次 WSS 在批准后打开视频流超时，未进入采样，第三次 QUIC 未启动。未证实超时原因。为避免前置拒绝与重放用例占用同一 HTTP 限流窗口，复跑前在测试中等待 1100 ms，位于计时区间外。脚本现在保留失败行，继续余下样本，最终仍返回失败。两次实验存在准备时间差，不能把全部改善归因于队列。

复跑三轮中转组分别有 4 帧 WSS 和 176 帧 QUIC，每轮均核对全部像素，未发生回退、重组丢弃或原生接收队列丢包。WSS 转发字节中位数为 13,790,090，升级组 WSS 和 UDP 分别为 758,075 和 13,615,156。两种模式均没有超过 250 ms 的冻结，无法计算冻结改善率。升级组的控制往返 P95 中位数比同期 WSS 高约 27%，按这个代理指标也未达到 5% 门槛。小样本合成视频没有覆盖真实编码器、屏幕展示、两段独立弱网或公网 MTU。**继续默认关闭。**

网络绑定修复 b4caed15 后，`./scripts/test-relay-quic.ps1 -ReuseNative -IncludeNat` 以 0 退出。增加缓冲后，单独运行上述比较脚本和 `--relay-udp`、`--relay-udp-load`、`--relay-nat-both`、`--relay-nat-idle` 均通过。128 对连接两轮结束时仍无登记残留，活动和静止双侧重映射分别用时 507.9 和 2814.5 ms。重新构建常规 ARM64 APK 并复跑 Android.Tests，未在本次修复后重新安装平板测试包。

### Linux 隔离网关短测

2026-12-28，在 Windows b76aac55 基础上加入 NetLab 测量工具。Windows 上运行合成 Host、测试 Viewer 和真实 Rendezvous。每次仅将 Host → Relay 或 Viewer → Relay 一侧的双向 HTTPS、WSS 和 UDP 经 Tailscale 送到 Linux 私有网络命名空间中的已连接套接字对。另一侧为 Windows 回环。TLS 仍由端点校验，只在测试 HTTP 处理器中将票据响应的 UDP 端口指向本机配对代理。该测试没有将 Rendezvous 部署到 Linux。每次均使用新实例、独立批准和相同的 1640×640 Deflate 图案序列，逐帧解码校验像素。测至序号至少 180，丢失帧没有补计为已解码。控制往返探针异步运行，最多一个在途，不阻塞视频读取。输入 P95 为合成移动事件后发送 ping 至收到 pong 的时间，不含真实显示。

配置为 100 Mbit/s，每个方向增加 20 ms，独立随机丢包 1%，无额外抖动，队列 96。40 ms 是附加 RTT，实际还包含外层网络与代理。TCP 由 Linux 内核执行重传，分段和合并会影响 netem 看到的包大小。UDP 在网关保持报文边界。每侧 3 轮，首轮 WSS 在前、次轮 QUIC 在前、末轮 WSS 在前。180 秒内启动并回收 12 次隔离任务，12 次均返回 `packetCleanup=true`。

[脱敏逐轮 CSV](RELAY-MEDIA-NETLAB.csv) 保留失败项。WSS 6/6 完成，均解码 180 帧。QUIC 4/6 完成，Viewer 侧第 1 轮和 Host 侧第 3 轮均记录 `udp_recovery_probe budget=0`，没有可验证的中转升级，未确定失败阶段。测试与汇总脚本都返回失败。下表仅统计两侧各 2 个配对完整的轮次，各列分别取中位数。冻结为超过 250 ms 的相邻解码间隔总和，单位 ms。首帧为审批命令到第一帧解码，升级组同样从 WSS 启动。

| 受影响链路 | 模式 | 有效 FPS | 首帧 ms | 冻结 ms | 帧龄 P95/P99 ms | 控制往返 P95 ms |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| Host | WSS | 29.93 | 993 | 0 | 78 / 103 | 66 |
| Host | QUIC | 4.46 | 993 | 14868 | 1598 / 1926 | 56 |
| Viewer | WSS | 29.91 | 1023 | 0 | 84 / 122 | 70 |
| Viewer | QUIC | 5.47 | 1136 | 12057 | 1583 / 1854 | 59 |

QUIC 完成组解码 91–105 帧，丢弃 60–66 个不完整帧，原生接收队列丢包计数均为 0，未发生回退。此条件下无损合成视频明显退化。样本量不足，不能推断 H.264 或真实公网表现。保持默认关闭。

复跑需要准备 [NetLab 网关](NETLAB-QOS.md) 并取得本次隔离测试授权。使用同一批构建的 `$staging`，每组硬性时间上限用 `-LimitSeconds` 指定。传入网关私网中的测试机地址，报告目录由脚本打印。汇总只导出白名单数值，遇到失败、未配对或不足三轮时仍保存明细并以非零退出。

```powershell
./scripts/netlab/relay.ps1 -Tests "$($staging.FullName)/Tests/RelaxDesk.Tests.dll" -HostDll "$($staging.FullName)/Host/RelaxDesk.Host.dll" -Peer (tailscale ip -4) -LimitSeconds 285 -Rate 100 -Delay 20 -Loss 1 -Jitter 0 -Rounds 3
python scripts/netlab/relay_report.py "$folder/samples.jsonl" "$folder/report.csv"
python -m unittest discover -s scripts/netlab
```

### QUIC 附着丢包和失败定位

上面两次升级失败的旧日志只记录了 `budget=0`，无法确定发生在注册、QUIC 握手还是媒体票据附着。以下是独立故障注入，未重跑网关。新版 Viewer 的 `relay_quic` 事件分开记录 DNS、领票、挑战、HTTPS 确认、本地打开、握手、请求、确认和媒体暂存。Host 记录代理登记、握手、请求、确认和 Control 结果。耗时从本端处理该轮 offer 开始累计，含注册。`staged` 只表示候选已暂存，实际视频路径仍以有效首帧后的 `video_path` 为准。

仅 Relay 在同一条固定证书的 QUIC 连接内等待 250、500 ms 后可各补发一次原附着请求。共享 Viewer 3 秒和 Host 4 秒的附着截止时间。Host 只消费一次票据，在原 Control 结果的 2 秒等待内只为完全一致的请求补发原确认，最多两份。Host 不增加 Control 读取器。Viewer 按实际重试次数限制迟到确认的过滤，要求长度、魔数及预算完全一致。没有改变 Relay 转发格式、视频数据报或 Direct、ICE 的重试策略。

在 Windows 原生 QUIC 和合成 Host 上使用 `--relay-host-quic-loss`、`--relay-host-quic-timeout`、`--relay-nat-blocked` 与正常的 `--relay-host-quic`。前两项在应用与 QUIC 之间丢指定附着报文。下表为单次测试，时间单位为 ms。

| 注入 | Viewer 阶段与结果 | 补发次数 | 累计耗时 | 观测 |
| --- | --- | ---: | ---: | --- |
| 无，两个序号 | media / staged | 0、0 | 60、37 | 两次均出新关键帧 |
| 首次请求丢失 | media / staged | 1 | 351 | 1199 B |
| 首次确认丢失 | media / staged | 1 | 295 | 1199 B |
| 三次确认全部丢失 | confirmation / timeout | 2 | 3017 | WSS 连续交付 92 帧 |
| 上一行后新序号，首次请求和首次确认都丢失 | media / staged | 2 | 807 | 1199 B |
| 一侧登记被阻 | challenge / failed | 0 | 4257 | WSS 交付 128 帧，新序号正常升级 |

每次成功升级后验证切回 WSS、256 KiB 文件内容与原 Control。另跑 `--quic-media` 99 项，含同一票据复用、变更预算、错误票据、取消、结果已到和有限次迟到确认。核心 36,135 项、`--relay-udp`、初始与后台 ICE、Android.Tests 和常规 ARM64 APK 构建通过。

ARM64 实机按上方独立包构建方法复跑，脚本使用 `-Usb -AttachmentLoss`，省略 `-DirectIPv6 -Rounds 30`。故障注入与 Windows 共用同一测试类，丢首个请求和首个确认。移动端用真实 MsQuic，在两次补发后通过绑定，经原 WSS 返回本代 result，完成 64 轮 1199 B 回包、16 帧像素校验及响应头缺失回退。四种原生 ICE 偏好均完成回环双向收发。测试后复查独立包和临时 USB 映射均已移除。本例经 USB 适配器，不能据此估算蜂窝或公网丢包率。

### 持续重组失败后的回退

上面的 Linux 测量暴露了帧重组持续失败、仍间歇交付完整帧的情形。此时心跳和少量成功帧可持续到达，单看 UDP 包丢失率或静默超时不足以识别退化。在 c27a27ed 的回环代理中单独复现：放行最初 300 个至少 1000 B 的数据报，随后每 100 个这样的大报文丢 1 个，TCP 不整形。修复前 Viewer 侧测试在 25 秒采样期限内未完成，Host 侧仅解码 74 帧，107 个重组丢弃，4.96 FPS，累计冻结 10743 ms，未切回 WSS。

据此给 QUIC 中转接收端增加了[持续重组失败判定](../design/WEAK-NETWORK-RECOVERY.md#设备中转的升级和回退)。阈值为实验值。Direct、ICE 和强制 UDP 不创建此计数器。只依据已收到部分内容且最终缺片的帧计数，不把 Host 主动跳帧或静止桌面视为丢失。复用本代回退请求、备用流和原有退避。没有改变数据包格式或默认开关。

| 本机回环，加入原因断言后 | 交付帧 | 有效 FPS | 冻结 ms | 持续丢失回退次数 |
| --- | ---: | ---: | ---: | ---: |
| Host 侧定期丢包 | 161 | 21.00 | 2139 | 1 |
| Viewer 侧定期丢包 | 162 | 21.03 | 2131 | 1 |
| Host 侧无丢包 | 180 | 29.68 | 0 | 0 |
| Viewer 侧无丢包 | 180 | 29.68 | 0 | 0 |

首次修复后跑同样的丢包场景分别交付 164 和 165 帧。上表来自追加原因断言后的复跑。每次在达到序号 180 后停止，切回 WSS 后不再注入 UDP 丢包，故障持续时间和总丢包数会相应缩短。不能按表中差值推算真实弱网收益。未重新使用 Linux 网关。复跑 `--quic-media` 共 70 项，`--relay-nat-idle` 静止 17042 ms 仍保持中转 QUIC，恢复更新 30 ms，结束时计数归零。

本地复跑只需同版测试和 Host 文件。在 Windows 仓库根目录，以前述 `$staging` 运行。丢包检查要求出现持续丢失回退，健康对照禁止回退。

```powershell
foreach ($leg in 'host','viewer') {
    $trial = @('dotnet', "$($staging.FullName)/Tests/RelaxDesk.Tests.dll", '--relay-lab-quic', "$($staging.FullName)/Host/RelaxDesk.Host.dll", $leg)
    python scripts/netlab/relay_loopback.py --drop-every 100 --expect loss-fallback @trial
    if ($LASTEXITCODE) { throw "Failed loss test $leg" }
    python scripts/netlab/relay_loopback.py --expect steady @trial
    if ($LASTEXITCODE) { throw "Failed clean test $leg" }
}
```

## 待验证的发布条件

1. 按[IPv6 矩阵](../design/IPV6-ICE-DIAGNOSTICS.md#5-测试和合入条件)在 Windows 和 Android 分开交替跑基线与改版，每条件每版至少 30 次。用独立 IPv4 信令和可控公网 IPv6 对等链路，在两端抓取外层族，分别核对提名、证书绑定、首帧与输入。隔离 STUN，检查仅用策略的禁用族零对等流量。将[本地 prflx 和双族竞争试验](ICE-FAMILY-EXPERIMENT.md)扩展至真实网络。补齐 NAT64、CGNAT、ULA、补收、Wi-Fi/蜂窝切换与 VPN。报告 10 秒首帧分子/分母、路径、60 秒升级、首帧 P50/P95 及冻结，分列双端可用 IPv6 的子集。
2. 在隔离 Linux 网关固定并重写公网端口，按[中转专项矩阵](../design/QUIC-MEDIA-RELAY.md#p4--必交测试与部署)重做并发与延迟，分列误转发字节、QUIC 拒收、业务误收、额度、WSS 停留及恢复 P95。分别注入单向丢失、双向中断和空闲恢复，在注册、附着、首帧、活动期切网。验证真实反代、Android ARM64、交互式 Windows Home 物理桌面和进程生命周期。检查套接字、缓冲区、后台任务、每核吞吐和长期残留。未验证安全桌面、跨用户或 UAC。
3. 校时后在两段分别注入 0/1/3/5% 丢包、突发、40/150 ms RTT 和抖动，同录屏、同编码画质及带宽，强制 WSS 与 QUIC 中转各至少三轮。记录首帧、超过 250 ms 的冻结总时长、帧龄 P95/P99、输入、有效帧率、画质、字节、各阶段回退及重连。冻结中位数下降 20% 和无损首帧、输入 P95 劣化不超过 5% 均未验证。
