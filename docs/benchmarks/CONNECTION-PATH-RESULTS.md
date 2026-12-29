# 连接路径优化实测

[实施设计与 R01–R12](../design/CONNECTION-PATH-OPTIMIZATION.md) · [两轮对照的 120 条原始样本](connection-path-runs.csv)

## P0 对照结果

在 Windows 回环实验中，旧 IP 将首帧拖到 Relay 就绪之后。新版在旧 IP 探测挂起 100 ms 后启动授权查询，无已知地址时立即查询。6 次旧 IP 连接和 6 次自动 TCP 重连都在首帧前找到了可信直连。热缓存命中均未查询。冷启动、热缓存和仅 Relay 的首帧中位数分别增加 14.62、2.72 和 0.24 ms。小样本无法判断这些差异是否稳定。

每组各 6 次。表中箭头左侧为 main `08d0e9f9`，右侧为本次实现。首帧单位为 ms。p50 取中间两项均值，p95 按最近秩取第 6 项。查询列为总次数，两个中转列按首帧确认时的实际通道分别统计。

| 场景 | 首帧 p50 | 首帧 p95 | 查询 | 控制中转 | 视频中转 |
|---|---:|---:|---:|---:|---:|
| 冷启动 | 415.22 → 429.84 | 467.98 → 515.47 | 6 → 6 | 0/6 → 0/6 | 0/6 → 0/6 |
| 热缓存 | 96.94 → 99.66 | 102.79 → 102.05 | 0 → 0 | 0/6 → 0/6 | 0/6 → 0/6 |
| 旧 IP | 810.96 → 210.83 | 837.39 → 218.72 | 0 → 6 | 6/6 → 0/6 | 6/6 → 0/6 |
| 仅 Relay | 201.40 → 201.64 | 216.73 → 231.05 | 0 → 0 | 6/6 → 6/6 | 6/6 → 6/6 |
| 自动 TCP 重连 | 204.99 → 103.35 | 222.04 → 107.16 | 0 → 6 | 6/6 → 0/6 | 6/6 → 0/6 |

重连组只请求视频恢复。原版 6/6 经 ICE 确认 PeerQuic，控制留在 Relay。新版 6/6 确认 DirectQuic，控制留在 DirectTcp。两组最终视频中转均为 0/6，其余场景最终路径与首帧一致。可靠流控制恢复单独验证。

### 取样与异常

- Windows、.NET SDK 11.0.100。使用本地 HTTPS 目录、WSS 中继、独立 Host 进程、固定证书指纹和预批准的临时设备。Host 生成合成画面并统计模拟输入。首帧从调用 `ConnectWithPassword` 计至读到并确认首个视频帧，排除应用启动、手工批准和 UI 绘制。查询数取设备密钥打开次数减去一次正式登录，并由测试断言。
- 每轮交替原版与新版的执行顺序。每个进程按表中顺序完成五个场景。冷启动为首次会话且地址缓存为空，热缓存预填有效端点，旧 IP 接受 TCP 后停在 TLS。前四组使用 TCP，重连组模拟原始 Auto 暂时回退 TCP，保留原设备证明并设置 `ReconnectOnly`。
- 使用同一 Host 与测试驱动，原版仅换入基线 Core 并模拟原有客户端能力。为在回环运行，两版只在显式测试开关开启时接受查询返回的回环候选。正式环境继续过滤回环地址。CSV 的 `host_reply` 列区分最后一次 Host 关闭修复前后的两组数据。上表取 `drain`，两版使用同一修复后的 Host。
- 早期一次复测在第 5 轮新版冷启动时查询失败，452 ms 记录失败，532 ms Relay 就绪，随后获批。测试因预期直连在读帧前中止，该轮无可比首帧。补充阶段日志后，另一次数据报测试捕获到设备授权期间 Relay 提前关闭。两次都回退到 Relay，无法确认第一次与第二次原因相同。
- Host 发送候选后立即断开，可能使转发端在交付最后一条 TLS 记录前停止。现在优先让查询方读完自行关闭，最多在原握手期限内额外等待 500 ms，期间不处理其他请求。未增加查询、重试或协议消息。测试验证了提前关闭保护和超时释放，数据报场景连续三轮通过。
- 修复前独立完成的六轮对照保留在 CSV 的 `immediate` 组。旧 IP 的首帧中位数为 822.32 → 215.93 ms，自动 TCP 重连为 216.55 → 109.68 ms，热缓存和仅 Relay 分别增加 2.84 和 16.68 ms。两组运行负载不同，不跨组归因。

## P0 回归范围

默认套件通过 36,305 项检查，另跑 47 项 TLS 会话配置、286 项弱网恢复和 99 项 QUIC 媒体检查。各套件覆盖有交集。真实 Host 矩阵包含 5 个基准场景和 10 个双平台设置场景，共 25 次会话。Android 测试、桌面 Viewer、Host 和 Android ARM64 Release 构建通过。

| 编号 | 证据 |
|---|---|
| R01–R03 | 可控时钟下热命中 20 ms，空缓存立即查询，首批 30 ms 失败立即查询，旧 IP 挂起时第 100 ms 查询、第 230 ms 直连。覆盖同端点、相反完成顺序、三方同时成功、迟到成功、已观察的指纹错误及可信替换。真实 TLS 错误证书用例同时检查新缓存。 |
| R04–R05 | 模拟查询挂起时 Relay 第 600 ms 就绪，640 ms 取消，等清理返回。交付前取消释放胜方，旧代失效阻止提交。另测拒绝旧提示后，旧代令牌已取消且新代令牌仍有效。 |
| R06 | 100 轮真实回环 TCP 套接字，交替取消和正常接管，逐轮等待任务结束、检查流关闭和对端 EOF。一次运行中取消至任务返回最长 0.139 ms。覆盖竞速资源释放，未做 100 次完整账号登录或长时间系统句柄采样。 |
| R07–R09 | Windows 进程分别以 Windows 和 Android 平台标记运行真实 Host。只有数据报或注入可靠流绑定超时时，视频确认 DirectQuic，控制保留 DirectTcp。支持可靠流时先确认视频，再双方提交控制到 DirectQuic。每次恢复并发上传 256 KiB，检查文件、音频和剪贴板流未被替换，Host 只收到一次模拟输入。 |
| R10–R11 | 明确 TCP、无 QUIC、Host 禁用 UDP、Host 无可用 ICE 库时不启动不适用的探测。注入 UDP 不可达后 TCP 仍可用。ICE 恢复确认 PeerQuic，控制留在 Relay。另测 WPF 实际重连和 Relay 回退、强制端点、相同设备凭据、拒绝未知和撤销设备。 |
| R12 | 见下方 P1。 |

### Android 运行时

隔离的 Debug 探针使用 Android 生产会话工厂、原生 QUIC 和同一 Host。目录经 ADB 反向转发，探针通过私有目录接收一次性配置。测试后移除映射并卸载临时包。

- x64 模拟器使用网关直连。首次冷 TLS 超出竞速窗口，后续按重连场景先做固定指纹状态探测。TCP 首帧约 3132 ms，8177 ms 收到直接恢复提议，8278 ms 暂存，8304 ms 确认视频 DirectQuic，随后提交控制到 DirectQuic。
- SM-X510 ARM64 实机通过 Relay TCP 重连。旧原生库下 ICE 曾超时，换用匹配的库后通过。一次复测中 Relay 在 1198 ms 就绪，直连分支取消至清理返回约 290 ms，3525 ms 确认 Relay 首帧。ICE 提名耗时 117 ms，4954 ms 确认视频 PeerQuic，控制保持 Relay。补充分段日志后再次运行，1255 ms 进入设备授权，1261 ms Relay 就绪，查询取消后约 270 ms 清理完毕，4040 ms 确认 PeerQuic。该次等待发生在授权阶段，DNS、建连和 TLS 已完成，未进一步区分序列化和流读写开销。
- 上述为协议和媒体帧确认时间。两台设备均未测屏幕实际显示延迟。尚需两台物理 Windows Home 设备在真实局域网、切网和锁屏环境下验证，尤其要采集首帧、查询阶段和取消耗时。未验证 UAC、硬件编码或长期稳定性。

## P1 单独评估

1. 复用 Host 调度。首帧后可见 offer、探测、暂存、提交与帧确认。网络变化测试在 TCP 持续输出期间撤销旧 ICE 并获得新票据。Relay QUIC 在 ICE 可用时稳定运行 16.14 s，未发生重叠探测，路径仍计中转。另一次 NAT 空闲测试稳定运行 17.03 s，链路失效后按原机制回退。保留健康 Relay QUIC 和纯 TCP 会话，不增加 Viewer 定时器或强制迁移。
2. 暂缓候选排序。此次数据能复现旧地址阻塞查询，未证明同网段地址经常排在首批四个并发槽之后。继续保留地址族偏好和各批原有上限。

## 复现

在 Windows 的仓库根目录使用 PowerShell 7 和 .NET 11，原生依赖可按 [Relay QUIC 脚本](../../scripts/test-relay-quic.ps1) 构建。下列命令使用专用输出目录。

```powershell
./scripts/build-native.ps1 -BuildDirectory build/quic-relay-native
./scripts/build-ice.ps1
$env:RELAXDESK_ICE_LIBRARY = (Resolve-Path build/ice-libjuice-windows/juice.dll).Path
dotnet build src/RelaxDesk.Tests -c Release -p:RelaxDeskIceTests=true -o build/path-opt/release
dotnet build src/RelaxDesk.Host -c Release -o build/path-opt/release-host
foreach ($dir in 'release','release-host') {
    Copy-Item build/quic-relay-native/Release/RelaxDesk.Native.dll "build/path-opt/$dir/"
}
$suite = 'build/path-opt/release/RelaxDesk.Tests.dll'
$hostApp = 'build/path-opt/release-host/RelaxDesk.Host.dll'
dotnet $suite
dotnet $hostApp --candidate-query-check
dotnet $suite --relay-host $hostApp
dotnet $suite --relay-background-ice-network-change $hostApp
dotnet $suite --relay-host-quic-auto $hostApp
dotnet $suite --relay-nat-idle $hostApp
foreach ($case in 'sample','wrong-pin','no-ice','explicit','no-quic','control','datagrams','refused','timeout','blocked','ice') {
    dotnet $suite --relay-path-matrix $hostApp $case
    if ($LASTEXITCODE) { throw "Failed $case" }
}
```

WPF 回退测试另需构建桌面 Viewer，把可执行文件路径作为最后一个参数运行 `dotnet $suite --relay-direct-control-wpf-reconnect $hostApp $viewerExe`。自动化只在会话层验证了可靠流控制升级，WPF 界面测试覆盖回退。

复现基线时，在独立目录展开 `git archive 08d0e9f9`，仅在该副本的 `SessionClient.Connect.cs` 对实时查询候选的 `DirectTcpCandidates.IsAdvertisable(endpoint.Address)` 增加 `|| AllowLoopbackDirectCandidatesForTests && IPAddress.IsLoopback(endpoint.Address)`。复制新版测试输出到 `build/path-opt/ref`，将副本的 RelaxDesk.Core 项目以 Release 构建到该目录。用 `dotnet build/path-opt/ref/RelaxDesk.Tests.dll --relay-path-matrix $hostApp baseline` 对照新版的 `sample`，各运行六次，收集 `PATH` 行。不要把基线开关用于生产程序。

Android 探针需以 `-c Debug -p:RelayProbe=true -p:RelaxDeskRequireIce=true -p:SkipProbeAssetCheck=true` 构建，指定匹配 ABI 的 `-r android-x64` 或 `-r android-arm64` 和 `RelaxDeskMobileNativeDir`。在空白测试配置下安装隔离包并授予必要的局域网权限，使用 `adb devices -l` 的 transport_id。运行 `dotnet $suite --relay-path-android $hostApp control $emulatorId` 或 `dotnet $suite --relay-path-android $hostApp ice $tabletId`，结束后卸载该测试包。控制场景使用模拟器专用网关，ICE 场景要求设备和 Host 可以交换 UDP 数据。
