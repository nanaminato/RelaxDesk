# 视频中转关联实验

## P0.1 进程边界

交互式共享由 HostShell 的 HostDirectoryPresence 持有目录密钥并调用 DeviceRelayHost.Run。
Attach 只读取本侧 WSS Control 升级响应。凭据留在隧道进程。RelayHostProcess 在建立本地 TCP 后创建一次性随机 256 位标识，
通过 HostProcess.Send 的继承标准输入向这一代 Host 登记，另在本地 TCP 的 TLS 数据之前写入标识。
该前缀只占本机控制连接 33 字节，不发给 Viewer。没有字段或不支持关联时完全沿用透明复制。

HostAdmission.Handle 读取前缀，仍按原流程验证 TLS、设备、登录、授权和会话占用。
合成 Host 使用 HostConnection.Run 的独立接入入口。两条路径都经过 RunApproved 和 VideoHostSession。
只有 CommitAdmission 成功后的媒体会话可以领取代理。领取从当前进程的登记表移除标识，
通过 CurrentUserOnly 单实例命名管道双向核对进程 PID，并核对两侧实际 TCP 四元组。
端口仅用于核对，不能单独领取。任何一步失败均不授予媒体能力。测试请求只有存活检查，授权未进入管道。

Control 退出取消拥有者任务并关闭管道，Host 会话结束释放客户端。重启后的进程无登记表。
交互式 Host 即使启用了服务输入，网络和媒体仍在普通 Host 进程中。Session 0 的 SignInListener
自己建立 WSS、接收 TCP，并且只提供登录前受限视频，没有 QUIC 恢复入口。该路径不创建代理；
交接后新会话重新认证。SYSTEM 输入辅助进程不持有媒体权限。

## 复测

```powershell
dotnet build src/RelaxDesk.Host -c Release
dotnet build src/RelaxDesk.HostShell -c Release
dotnet build src/RelaxDesk.Tests -c Release
$tests = 'src/RelaxDesk.Tests/bin/Release/net11.0/RelaxDesk.Tests.dll'
dotnet $tests --relay-association
dotnet $tests --relay-host src/RelaxDesk.Host/bin/Release/net11.0-windows/RelaxDesk.Host.dll
```

Windows x64、.NET 11.0.100 下两项通过。第一项并发建立七条本机 TCP，反向登记和领取，
覆盖交叉、重复、错误 PID、取消、关闭后迟到、新登记表及关闭 A 后 B 可用。
第二项通过 Kestrel 测试中间件注入随机响应头，真实 WSS 经 Host 子进程完成固定证书、审批、连接、
输入和合成视频，检查代理可用和别名切换后的 origin。实际 Host 采用 SingleSessionAdmission，
第二个 Viewer 必须通过接管流程，没有绕过单活动会话限制。未验证真实 SCM、受限令牌降权、跨用户登录和 NAT 端口复用。

## Android 升级响应与原生库

在只读 x86_64 Android 模拟器运行独立包名测试，测试目录含打补丁的 x86_64/libjuice.so。
脚本拒绝覆盖已安装的同名包，临时启动只监听 Windows 回环的 Kestrel，并在结束时卸载测试包。
模拟器通过标准网关访问测试服务，固定本次证书摘要。Windows Schannel 直接使用临时内存密钥时
握手在证书回调前失败，测试服务经 PKCS#12 重新导入密钥后通过，未更改产品校验。

```powershell
dotnet build src/RelaxDesk.Android -c Release -r android-x64 -p:RelayProbe=true -p:SkipProbeAssetCheck=true "-p:RelaxDeskMobileNativeDir=$pwd/build/relay-test-native"
./scripts/test-android-relay-headers.ps1 -Transport $emulatorTransport -Apk src/RelaxDesk.Android/bin/Release/net11.0-android37.0/android-x64/com.relaxdesk.test.relayheaders-Signed.apk
```

两次 TLS 均为 PartialChain 且匹配固定摘要。响应头存在时获得授权，模拟剥离时未获得授权，
两次均收到二进制 WSS 消息。补丁版 ICE 运行库自检通过。未验证实体 ARM64、真实反向代理和蜂窝网络。
