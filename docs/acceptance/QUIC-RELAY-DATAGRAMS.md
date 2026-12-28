# P0.2 原始 UDP 实验

```powershell
./scripts/build-native.ps1 -BuildDirectory build/quic-relay-native
dotnet build src/RelaxDesk.Smoke -c Release
$smoke = 'src/RelaxDesk.Smoke/bin/Release/net11.0-windows/RelaxDesk.Smoke.dll'
$native = 'build/quic-relay-native/Release/RelaxDesk.Native.dll'
1..3 | ForEach-Object { dotnet $smoke --quic-relay-probe $native; if ($LASTEXITCODE) { throw 'probe failed' } }
dotnet $smoke --quic-datagram-probe $native
```

Windows x64 .NET 11.0.100 自带 MsQuic，Schannel。每轮两种外层地址族，每种各运行两组并发测试。
单端口转发器只绑定回环，预置本进程持有的四个外侧 socket。每个代理另有一个 IPv4 回环 socket。
外层 IPv4 开启 DF。仅中转专用的原生入口将内层 IPv4 MTU 的上下限均设为 1260。
逐包从发出侧到转发器、从转发器到接收侧核对整个 UDP 载荷和边界，不解析 QUIC。
使用真实端到端证书固定和一次性媒体票据，按协商预算发送每帧不同的伪随机字节。

| 外层 | 场景 | 通过的帧 | 双向首包 / 最大 UDP 载荷 | 协商预算 |
| --- | --- | --- | --- | --- |
| IPv4 | 并发两对 | 144/144 | 1232 / 1232 B | 1199 B |
| IPv6 | 并发两对 | 144/144 | 1232 / 1232 B | 1199 B |
| IPv4 | A 下行超过 256 B 丢弃 | B 72/72，A 3/3 未附着 | 1232 / 1232 B | B 1199 B |
| IPv6 | A 下行超过 256 B 丢弃 | B 72/72，A 3/3 未附着 | 1232 / 1232 B | B 1199 B |

每帧 65536 B，原样转发，新增 0 B。普通直连数据报、反向回应、错误证书拒绝回归通过。
首次重复测试发现先释放 Viewer 后关闭代理会触发 Windows UDP 10054，改为先取消并收完代理任务，随后重复三轮。
这是本机受控实验，未抓公网包或证明实际 IPv4 无分片，未解析或统计合并 QUIC 包的数量。
未覆盖 Android 原生 MTU、Linux 公网、NAT 重映射、跨机负载与弱网性能。不得据此默认启用或替代 WSS。

## 安全边界

外层来源键只表明当前可见的网络地址。伪造已绑定来源可以消耗出口和对应配额。
NAT 重分配时旧下行可能到达新设备，迟到密文也可能按新表转发，任何有限冷却都无法保证转发层代次隔离。
接收端 QUIC 和媒体附着仍须独立认证。要求转发前逐包认证、严格隔代或无法承受上述出口风险的环境须保持关闭。
限额、撤销、键复用与并发清理在有授权状态的 Broker 测试中单独计数。
