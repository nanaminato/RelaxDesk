# 内置麦克风重定向

## 当前可运行范围

机器服务模式下，Host 只向建立会话前已记住的 Viewer 设备提供驱动转发资格。Viewer 显式开启麦克风时，LocalSystem Broker 核对当前 Windows 登录，以该用户身份检查现有设备信任列表，并通过附件要求 Viewer 对一次性挑战签名。签名绑定当前 TLS 证书。Broker 验证设备密钥并复查信任后，才可为该登录签发写入句柄。Host 端无需逐次确认。Broker 管道结束或 Windows 会话租约撤销时，Broker 撤销对应句柄授权。

生产隔离门槛在 Host、Broker 和驱动中继续保持禁用。默认组件不会签发句柄或注册私有控制设备，默认 WaveRT 输出继续使用静音。运行 `dotnet run --project src/RelaxDesk.Smoke -- --virtual-microphone-authorization` 可在没有驱动和 Opus 的环境验证设备信任、挑战签名、重放拒绝和撤销。真实句柄签发、已安装驱动的 I/O 及跨登录会话读取隔离均待实测。

安装器运行时检查使用隔离的非提权测试配方和占位载荷。通过 `/DIR` 指定其他目录时，安装器在写入前返回 7，并输出要求使用默认 Host 目录的提示。编译检查也确认 Viewer 拒绝启用机器级 Host 配方。此测试未执行管理员安装或 PnP 操作。

同类隔离配方还完成了一次真实的安装器与卸载器往返。模拟维护程序返回 3010 时，卸载器显示重启提示并保留维护程序与卸载器。模拟维护程序随后返回 0，第二次运行成功删除已安装的程序。Windows 本次未重启，也未安装或移除驱动。

当前 Release 合成负载复测在同一本地 TLS 会话内依次停用、启用、再次停用麦克风，各约五秒。Host CPU 时间增量分别为 781.2、843.8、812.5 ms，窗口末工作集为 67.74、68.93、70.95 MiB，画面帧数为 137、138、139，控制往返延迟 p95 为 0.547、0.329、0.418 ms。开启窗口传输 250 帧，共 26,098 字节（含 RDM2 帧头，约 41.7 kbit/s），测试通过。控制往返时间仅表示本机回环协议响应。真实输入、渲染和录音端点的延迟需另行测量。

同一台 Windows 主机上的录音探针在受限进程中停于线程桌面检查。从可访问交互桌面的进程重跑后，探针成功枚举 WASAPI，但找到 0 个 RelaxDesk 录音端点。这与 PnP 探针的 `NotPresent` 结果一致，说明本轮未进入设备打开和采集阶段。

当前 Windows 验证环境中，PnP 探针未发现 RelaxDesk 虚拟麦克风实例，当前用户和本机个人证书存储也未枚举到代码签名证书。Release 合成音源通过 Opus 和证书固定 TLS 回环。2,000 帧测得编解码耗时 p95 为 0.051 ms，进程 CPU 时间增量 109.4 ms，Opus 负载 32.4 kbit/s，进程工作集 30.0 MiB，TLS 首次发送至测试接收端 29.3 ms。该测量范围截止于测试接收端，完整录音链路的延迟和兼容性仍待实测。

当前交付是 Windows 音频基础和可执行回环验证。Windows WASAPI 可以枚举输入设备、选择默认通信麦克风或指定端点，并请求共享模式 48 kHz 单声道 PCM16。采集工作器按需创建，在设备失效时有限重试，并支持切换设备、调整码率、静音、增益和峰值。源端按 20 ms 编帧，默认 Opus 32 kbit/s。发送队列容量为两帧，已经排队超过 100 ms 的样本丢弃。接收缓冲最多六帧，播放前等待两帧。延迟过久或重复到达的帧丢弃，最多连续补偿三帧，之后送静音。回环使用证书固定的 TLS 与合成接收器。Host 侧要求目标设备在会话建立前已获信任，由 Viewer 本次显式开启，并将一次性附件票据绑定到已认证控制会话、Windows Session ID、用户 SID 与登录 LUID。票据八秒内有效。撤销后停止接收器输出，接收器清理结束后才可将端点租给下一连接。当前测试验证了应用层生命周期，Windows 音频设备读端隔离仍需验证。

Windows Viewer 在 Opus 随包提供时提议麦克风格式。正式 Host 目前返回不可用或驱动诊断状态。仅本机回环的合成 Host 测试模式会确认格式、处理启停、解码合成音频并保持视频连接。该模式把 PCM 送到用于验收的接收器，Windows 端点仍保持静音。现有系统音频继续使用独立通道和 PCM 流。Android 采集按 Windows 端验收通过后再实施。

## Host 设备与会话边界

已核查 Windows 自带的按会话音频枚举接口。Microsoft 将 `GetTSAudioEndpointEnumeratorForSession` 定义为 RDS 会话调用自定义枚举器的回调，客户端 Windows 无受支持版本。因此不能用它为 RelaxDesk 控制的 Windows Home/Pro 物理桌面提供会话隔离。Server 上的 RDS 音频端点也无法证明当前 PortCls 端点的 WASAPI 读端已隔离。 [Microsoft RDS 会话端点枚举文档](https://learn.microsoft.com/en-us/windows/win32/termserv/gettsaudioendpointenumeratorforsession)

麦克风流使用 RDM2 帧格式。设备切换、静音切换和采集间断会在第一个实际发出的新帧上标记边界。Host 收到边界后剔除旧队列、重新预缓冲，并在解码新帧前清除旧的 Opus 状态。

SysVAD 适合作为了解 Windows 音频端点与 PortCls WaveRT 的参考。正式设备只需一个采集端点，不需要示例的扬声器、音效和虚拟测试音。设备名为 RelaxDesk Virtual Microphone。签名的 INF、CAT 和设备驱动应单独分发于 Host 部件。 [Microsoft SysVAD 示例](https://github.com/microsoft/Windows-driver-samples/tree/main/audio/sysvad)

全局可见设备的生产者授权和读端授权分别验证。Service 从已验证的本机连接令牌取得 Windows 用户 SID、AuthenticationId 和 Session ID，把单会话租约绑定到已批准连接和当前采集代次。驱动的数据入口仅接受经验证的生产者。读端需要独立证明原始音频客户的授权身份。AudioSrv 或 audiodg 的代理身份、设备 DACL、单个当前活动会话或 WTS 枚举结果都不能单独证明应用读端隔离。若无法验证读端隔离，拒绝激活并输出静音。锁屏、用户切换、MSTSC 切换、租约失效和异常断开需要使驱动独立清空缓冲并回到静音。

设备对象的 SDDL 可用于限制私有写入通道，但无法单独限制音频引擎向哪个共享模式客户端交付数据。逐流音效（SFX APO）也不适合作为读端权限边界。Windows 的 RAW 流不会加载 SFX，而同一个预分流的模式音效又可服务多个客户端。实验室验收应分别记录共享、RAW 和独占模式，在启用真实输入前验证应用可见的读取边界。[设备对象 SDDL](https://learn.microsoft.com/en-us/windows-hardware/drivers/kernel/sddl-for-device-objects) · [Windows APO 架构](https://learn.microsoft.com/windows-hardware/drivers/audio/audio-processing-object-architecture)

远程桌面服务的公开 AudioEndpoint 函数可获取指定会话的端点枚举器。公开接口说明了端点如何向音频引擎提供缓冲和状态，但未提供独立 Host 注册任意用户会话录音设备的入口。RelaxDesk 不依赖 RDS 内部注册机制，Windows Home 和独立控制物理桌面仍是本功能的验收目标。[RDS AudioEndpoint 函数](https://learn.microsoft.com/en-us/windows/win32/termserv/remote-desktop-services-audioendpoint-functions) · [RDS AudioEndpoint API](https://learn.microsoft.com/en-us/windows/win32/termserv/terminal-services-audioendpoint-api-reference)

共享模式需要分别检查应用打开端点时的授权和音频引擎向应用分发数据时的隔离。Windows 音频引擎运行在独立的受保护进程中，是 WaveRT 端口的主要客户。WaveRT 将循环缓冲区直接映射给端口客户，因此即使只建立一个内核采集流，仍需验证该流的数据会交给哪些应用登录会话。隔离验收应同时运行两个登录会话的共享模式客户端，并覆盖先打开观察方再建立授权流、授权流运行时打开观察方、授权撤销后观察方保留原有句柄这三种顺序。独占模式结果单独记录。[Windows 用户模式音频组件](https://learn.microsoft.com/en-us/windows/win32/coreaudio/user-mode-audio-components) · [WaveRT 缓冲区模型](https://learn.microsoft.com/en-us/windows-hardware/drivers/audio/understanding-the-wavert-port-driver)

共享模式下，Windows 音频引擎在应用与驱动之间建立连接。即使可以查询音频会话的 PID，跨进程音频会话也只报告创建会话的初始 PID。这些接口可用于诊断，但无法证明每个收到 PCM 的客户端都属于获授权的登录。发布前应使用两个实际 Windows 登录并行打开同一端点，分别验证获授权客户端可识别测试音，以及另一登录从授权开始到撤销的整个期间始终读到静音或被拒绝。还应让第二个客户端分别在第一个客户端前后打开端点，覆盖音频引擎复用已打开流的情况。 [Windows 音频架构](https://learn.microsoft.com/windows-hardware/drivers/audio/windows-audio-architecture) · [GetProcessId 返回值](https://learn.microsoft.com/en-us/windows/win32/api/audiopolicy/nf-audiopolicy-iaudiosessioncontrol2-getprocessid)

ACX 也已纳入评估。其捕获回调按 ACX 流对象交付捕获包，公开接口说明没有给出对音频引擎下游每个应用登录令牌的访问方法。因而替换 PortCls 并不能单独建立共享模式的读端授权。RDS 自定义枚举器允许在受支持的远程桌面协议提供程序内实现 `IAudioInputEndpointRT`，其选择由 RDS 服务驱动，无法覆盖 RelaxDesk 共享的 Windows Home 物理桌面。 [ACX 流式传输](https://learn.microsoft.com/en-us/windows-hardware/drivers/audio/acx-streaming) · [Windows 共享音频引擎](https://learn.microsoft.com/en-us/windows/win32/coreaudio/user-mode-audio-components) · [RDS 自定义端点](https://learn.microsoft.com/en-us/windows/win32/termserv/implementing-an-audio-endpoint-enumerator)

每流音频效果 SFX 在捕获音频分流后运行，但 Windows 10 的 RAW 流可以绕过 SFX。依赖 SFX 拦截驱动中的私有 PCM 会留下绕过路径，只在 SFX 中注入 PCM 又会遗漏 RAW 客户端。验收时需分别检查共享模式、可用时的 RAW 与独占模式，以及直接打开 KS 采集接口的路径。任何未经授权的读取路径都必须拒绝访问或只得到静音。 [Microsoft APO 架构](https://learn.microsoft.com/en-us/windows-hardware/drivers/audio/audio-processing-object-architecture)

独立的 Viewer → Host 麦克风流复用现有会话票据、证书校验和 TLS 附件机制。Host 上已有的设备信任、Broker 的本次设备证明与 Viewer 的显式开启共同授权采集。停止、重连和更换目标登录会使旧代次失效。设备状态走控制消息，Opus 载荷走独立附件。Viewer 用控制往返时间和本地发送队列丢帧次数判断拥塞，连续三次高延迟或队列丢帧后降至 20 kbit/s，连续八次低延迟且无队列丢帧后恢复至 32 kbit/s。

驱动侧 PCM 缓冲只保留最近 60 ms，绑定登录会话和单调递增的采集代次。生产者失联 150 ms、授权撤销或设备离开工作电源状态时，读端收到静音，旧数据清空。休眠期间拒绝绑定和写入，唤醒需要取得当前电源周期的新授权。用户态原生测试和跨语言回放覆盖缓冲行为。生产 IOCTL 路由及可验证读端身份的 WaveRT PCM 接入仍待实现。

生产者接口版本 RMC1 使用固定 16 字节的小端头，包含操作与采集代次。打开和停止命令没有负载，单帧写入要求附带恰好 1,920 字节 PCM。请求没有身份字段，驱动必须从已验证的生产者文件上下文确定目标。每个写端只拥有自己已绑定的代次，文件关闭时撤销并清空该代次。当前提供 C# 请求编码、C++ 校验与接收器的生产者适配。适配器接收由 Broker 提供的专用设备句柄，对 IOCTL 0x0022A100 执行绑定、写入和撤销。撤销返回失败时仍关闭句柄，驱动侧文件清理负责最后的撤销。当前尚未注册设备接口，测试使用替身验证句柄生命周期。

## 验证方式

正式 Host 打包的拒绝路径已用新生成的未签名目录文件验证。即使传入的 SHA-256 完全匹配，SignTool 仍会拒绝该目录文件，打包脚本随后清理临时目录。正式签名产物的正向打包测试仍待执行。

角色包验收调用包内的 RelaxDesk.Host.exe，通过 `--virtual-microphone-verify-host-package <Host 包目录>` 核对驱动三件套和发布签名。Windows SetupAPI 在当前系统验证该包时，仅受信的实验 Authenticode 发布者不足以通过该检查。

正式签名驱动可由本机管理员显式运行 `RelaxDesk.Host.exe --virtual-microphone-install <Host 包目录>` 进行安装或升级。该入口要求包位于 Program Files 下，且目录和成员文件的写权限受保护。它拒绝远程监听入口、实验签名和不明确的 PnP 状态，并在 Windows 未要求重启时复查驱动的运行版本。普通的应用安装不会调用这项维护命令。

包含通过正式签名校验的驱动时，Inno 打包配方选择机器级 Host 部署，并将维护程序和驱动包安装到 Program Files。普通 Host 安装仍使用 LocalAppData。机器级卸载先运行已验证的维护程序，再删除应用文件。应用更新时比较 CAT、INF 和 SYS 三个哈希。三者一致时保留已安装驱动，任一不同则先用旧签名包清理旧驱动，更新后仍按需安装新版。维护命令在请求重启时返回 3010，安装器保留旧包供重启后继续清理。Inno Setup 7.1.1 已使用占位载荷完成普通 Host、机器级 Host 和 Viewer 的 `--output=no` 编译检查。正式签名包与实际安装、更新、卸载仍待验收。

正式卸载可显式运行 `RelaxDesk.Host.exe --virtual-microphone-uninstall <Host 包目录>`，要求使用与待卸载驱动一致的受保护发布包。维护命令会逐文件核对 Driver Store 中的副本，只移除匹配的实例和发布 INF。如果设备已移除而驱动包仍在，可重跑同一命令，在 Driver Store 中找到唯一逐文件匹配的副本后继续清理。也可在命令末尾指定原来的 `oemNN.inf` 重试。应用卸载器尚未自动调用此命令。

Host 本机设置中的「安装或升级虚拟麦克风」和「卸载虚拟麦克风」调用上述维护命令。用户点击后，先异步核对 Host 程序、运行时目录和驱动包，再请求 Windows UAC。共享期间不可启动驱动维护。普通用户目录中的 Host 包仍需先通过受保护的发布部署流程。

安装与升级验收时，操作前后均在同一个 Windows 登录下运行 Smoke 的 `--microphone-default-devices`，比较 Console、Multimedia、Communications 三个角色的默认输入端点指纹。另在原本没有录音端点的机器上单独记录 Windows 的自动选择行为。RelaxDesk 不调用设置系统默认输入的接口。Windows 的 `NeverSetAsDefaultEndpoint` 同时禁止自动及用户手动选择，因此当前没有使用该属性。 [Microsoft 默认端点选择](https://learn.microsoft.com/windows-hardware/drivers/audio/default-audio-endpoint-selection) · [NeverSetAsDefaultEndpoint 属性](https://learn.microsoft.com/en-us/windows-hardware/drivers/audio/pkey-audiodevice-neversetasdefaultendpoint)

在 Viewer 所在的交互桌面运行 `--microphone-capture` 并在就绪后的 3 秒内发声，验证默认通信输入设备。也可以传入 WASAPI 端点 ID 来验证指定设备。探针只输出统计，不保存录音。

实验驱动安装和升级均须通过 `-SmokeApplication` 指定同版本的 Smoke 程序。首次安装检查现存及残留的设备实例，再通过 Windows SetupAPI 注册根设备并安装经过签名检查的驱动，无需 DevCon。驱动安装失败时会尝试移除刚注册的设备。首次安装和升级未要求重启时，脚本会重新查询 PnP，确认目标版本已经启动。

实验卸载若已移除设备、但未删除驱动库中的包，可使用报错中给出的 `-PublishedInf oemNN.inf` 重试。脚本仍会核对驱动包的提供方和原始 INF 文件名，删除后重新检查驱动库。

已用两个并发 PowerShell 执行上下文验证维护锁。安装锁被占用时，卸载等待五秒后停止，未调用 PnPUtil。测试使用模拟的 Driver Store 条目，没有修改实际设备或驱动库。

双登录测试时，可在观察方运行 `--virtual-microphone-wasapi silence 30`。等待输出 `WASAPI ready` 后，在另一登录执行开启、停止或切换。观察方保持同一录音流，直到完整检测窗口结束。参数允许 3 至 300 秒。检测到非零样本、录音中断或采样量不足时，探针返回失败。

观察方在授权流运行期间打开端点时，日志核验加上 `-ObserverStart DuringAuthorized`。观察方须与授权探针同时采集至少三秒，并保持采集到授权探针结束之后。有明确打开拒绝时使用 `-ExpectOpenDenied` 检查拒绝发生在授权窗口内。

驱动安装后先运行 `--virtual-microphone-wasapi format`，读取 Windows 共享音频引擎实际采用的混音格式，无需启动录音。探针核对 48 kHz 单声道，并记录容器位深和格式标记。Windows 的内部混音表示可以与驱动的 16 位 PCM 数据格式不同。

支持 RAW 的系统可再运行 `--virtual-microphone-wasapi raw-silence 30`。探针显式请求 RAW，端点拒绝该模式时报告打开失败，不会回退到普通共享模式。获授权登录使用 `--virtual-microphone-wasapi raw-tone 600 20` 连续检测已知频率的测试音，共享模式使用 `tone 600 20`。观察方先打开端点，再启动正向探针。保留双方的日志，用 UTC 起止时间确认静音检测覆盖整个正向检测窗口，并核对端点指纹相同、登录标识不同。正向探针要求采集连续且在检测窗口内匹配足量的测试音帧。

用 `./scripts/test-virtual-microphone-isolation-logs.ps1 -AuthorizedLog authorized.log -ObserverLog observer.log` 核对共享或 RAW 模式的双登录日志。两个文件各保留一次探针的标准输出和错误输出。脚本核对完整重叠、登录标识、端点、模式、采样数、连续性、测试音及静音。观察方无法打开设备时，先启动正向探针，再用 `-ExpectOpenDenied` 核对观察方是否在正向检测窗口内打开了同一端点并收到 `E_ACCESSDENIED`。同时确认观察方的 Windows 麦克风隐私设置允许测试应用使用录音设备，排除系统通用权限导致的拒绝。独占模式仍按下面的步骤单独记录。

独占模式分别用 `--virtual-microphone-wasapi exclusive-tone 600` 和 `--virtual-microphone-wasapi exclusive-silence 30` 验证。先在获授权登录独占读取测试音，再交换顺序并让未获授权的登录先打开。独占冲突本身不能作为隔离证据。

```powershell
git clone --depth 1 --branch v1.6.1 https://github.com/xiph/opus.git build/opus/source
./scripts/build-microphone-opus.ps1
./scripts/test-virtual-microphone-buffer.ps1
./scripts/test-virtual-microphone-format.ps1
./scripts/build-virtual-microphone-driver.ps1
dotnet build RelaxDesk.sln -c Release --artifacts-path build/microphone -p:RelaxDeskOpusDirectory="$PWD/build/opus/codec"
./build/microphone/bin/RelaxDesk.Tests/release/RelaxDesk.Tests.exe --microphone-contracts
./build/microphone/bin/RelaxDesk.Smoke/release/RelaxDesk.Smoke.exe --virtual-microphone-producer
./build/microphone/bin/RelaxDesk.Smoke/release/RelaxDesk.Smoke.exe --microphone-codec
./build/microphone/bin/RelaxDesk.Smoke/release/RelaxDesk.Smoke.exe --microphone-codec build/microphone-driver/rdm2-boundary.rmc
./scripts/test-virtual-microphone-buffer.ps1 -FixturePath build/microphone-driver/rdm2-boundary.rmc
./build/microphone/bin/RelaxDesk.Smoke/release/RelaxDesk.Smoke.exe --microphone-opus build/microphone-driver/loopback.rmc
./scripts/test-virtual-microphone-buffer.ps1 -FixturePath build/microphone-driver/loopback.rmc
./build/microphone/bin/RelaxDesk.Smoke/release/RelaxDesk.Smoke.exe --microphone-devices
```

本机实际 Host 与 SessionClient 的测试需要将生成的 `opus.dll` 放在 Host 和 Smoke 可执行文件旁，随后运行以下命令。正常路径覆盖同一会话两次启停、票据更新、并发启用拒绝以及视频继续出帧。不可用路径验证 Host 不会签发票据。

```powershell
$smoke = './build/microphone/bin/RelaxDesk.Smoke/release/RelaxDesk.Smoke.exe'
$hostApplication = './build/microphone/bin/RelaxDesk.Host/release/RelaxDesk.Host.exe'
Copy-Item -LiteralPath 'build/opus/codec/opus.dll' -Destination (Split-Path $hostApplication)
& $smoke $hostApplication --video-microphone-fixture
& $smoke $hostApplication --video-microphone-negotiation
```

唯一新增的编解码依赖是 Xiph libopus 1.6.1。脚本核对官方标签的提交并保留上游 BSD 许可和随附声明。 [官方发布和源码](https://opus-codec.org/downloads/)

## 本次实测

Windows Server 2022 Standard，构建 20348，.NET 11 Release。2,000 个合成 20 ms 帧的编解码耗时 P95 为 0.051 ms，测试进程累计 CPU 时间为 109.4 ms，Opus 平均净载荷为 32.4 kbit/s。单次固定证书 TLS 回环从第一帧发送到测试接收器首次输出非静音用了 25.5 ms。测试进程工作集为 42.1 MiB。数据未包含真实麦克风、驱动和应用开销。

RDM2 的 `--microphone-codec` Release 测试处理 2,000 个合成帧，编解码 P95 为 0.050 ms，进程 CPU 时间为 109.4 ms，编解码线程平均每帧分配 112 字节。Opus 净载荷为 32.4 kbit/s，计入 24 字节 RDM2 帧头后为 42.0 kbit/s，尚未计入 TLS 和网络包头。此轮进程工作集的前后差值为 −0.15 MiB，单次短测不能据此估计常驻内存增量。

在同一合成信号上切换到 16 kbit/s 目标并测量 200 帧，实际 Opus 净载荷为 17.8 kbit/s，计入 RDM2 帧头为 27.4 kbit/s。测试断言降低编码目标后净载荷确实减少。Windows 真机的网络带宽和调整过程仍需测量。

使用 `RelaxDesk.Smoke.exe <RelaxDesk.Host.exe> --video-microphone-load` 在同一固定证书 TLS 会话中预热五秒，再分别测量停用、启用、重新停用各约五秒。一次 Release 运行中，Host 累计 CPU 时间依次为 750.0、796.9、750.0 ms，窗口末工作集为 67.05、68.77、70.12 MiB，收到的视频帧数为 137、139、139。启用窗口发送 252 个麦克风帧，含 RDM2 帧头共 26,308 字节，约 41.8 kbit/s。画面、系统声音和麦克风音源均为合成数据。短窗口的进程资源用量包含视频和系统声音工作，仍需在真实 Windows 采集、虚拟端点和语音应用上重复测量。

另一轮相同基准增加了 TLS 控制心跳往返计时。三个窗口的 P50 依次为 0.270、0.237、0.253 ms，P95 为 0.536、0.358、0.424 ms。收到的视频帧数为 137、139、138。此处只测控制消息往返，不包含 Windows 输入注入、渲染或物理设备的响应。

Viewer 默认采用 32 kbit/s。连续三次观测到高控制 RTT 或发送队列丢帧时降至 20 kbit/s。如果随后连续三次仍有队列丢帧，则降至 16 kbit/s。每经过八次低 RTT 且无队列丢帧的观测，上调一档。

Host 连续 15 秒没有收到可进入抖动缓冲的麦克风帧时，关闭麦克风附件、清理输出并释放授权。静音帧仍是有效帧。麦克风附件超时与控制会话的生命周期独立。

接收缓冲从入队时间和同一采集周期的源时间戳两方面淘汰旧帧。若可靠通道在停顿后同时交付新旧帧，落后最新源时间超过 120 ms 的帧会被丢弃。采集重新开始时重置比较基准，无需两台机器同步时钟。

Viewer 在采集以及发送排队帧前分别检查本机交互桌面。检测到锁屏或桌面不可访问时结束当前麦克风附件。已开始的网络写入无法撤回。这个检查只在启用麦克风时执行。在当前交互桌面运行 Release `--microphone-desktop-cost`，连续 2,000 次真实 Windows 权限检查的 P50 为 140.0 µs，P95 为 355.4 µs，进程累计 CPU 时间为 62.5 ms，每次托管分配 152 字节。此微基准未开启录音、网络传输或远程画面。

Viewer 在麦克风启用期间还订阅本地 Windows 会话通知。收到锁屏、注销、控制台断开或远程桌面断开通知时取消麦克风，并提示本地桌面不可用。解锁或重新连接后，需要用户再次启用麦克风。 [Windows 会话通知](https://learn.microsoft.com/en-us/windows/win32/termserv/wm-wtssession-change)

采用可访问 Windows 用户证书存储的执行环境，RDM2 固定证书 TLS 回环从首帧写入到合成 PCM 接收器首次输出非静音为 29.1 ms。真实 Host 进程通过了两次启停、并发拒绝、票据更新、状态查询和视频连续性验证。该环境中的 WASAPI 输入端点数为零，虚拟驱动 PnP 状态为 `NotPresent`。

`--video-microphone-fixture` 还验证了系统声音通道。两个麦克风启停周期中，测试在麦克风播放时和停止后都收到递增序号的系统 PCM 帧，视频通道在最后仍可读取。音源均为合成数据，实际声卡、回声和应用兼容性仍需真机验收。

## 设备与发布验收

本轮使用同一 .NET SDK 重新构建基线 `c9718b9` 和当前工作区的 Release 解决方案。Core、Windows、Viewer 和 Host 四个 DLL 分别增加 36,352、33,792、11,776 和 5,120 字节，合计 87,040 字节。随包分发的 Opus DLL 每个角色 617,472 字节。当前未签名 SYS 和 INF 共 20,921 字节，只用于估算 Host 侧体积。这些数据来自构建产物，正式签名安装包的压缩后增量仍待测量。

重新测量时，用 `Compress-Archive -CompressionLevel Optimal` 分别压缩基线与当前 Release 的 Core、Windows 和对应角色 DLL。当前归档计入 Opus DLL 和许可证，Host 额外计入未签名 SYS 和 INF。Host 样本由 648,487 增至 1,050,555 字节（+402,068），Viewer 由 855,607 增至 1,248,548 字节（+392,941）。样本包含这几个 DLL 在基线之后的全部变更。完整角色包及正式签名 CAT 的体积仍需单独测量。

更新后的 Release 对比仍以 `c9718b9` 为基线。Viewer 的 Core、Windows、Viewer 程序集及 Opus 合计增加 710,144 字节。Host 的 Core、Windows、Host 程序集、Opus 与未签名 SYS/INF 合计增加 731,577 字节。将同一组文件按角色分别压成 ZIP，Viewer 增加 389,168 字节，Host 增加 397,156 字节。此比较包含基线之后的其他代码改动，仅计入所列文件，未包含完整安装器、许可证和签名目录。

### 共享模式读取隔离

WASAPI 共享模式由 Windows 音频引擎在应用捕获缓冲区与设备之间转送音频。当前 WDK 的 `IMiniportWaveRT::NewStream` 只提供端口流、引脚、方向和格式，未提供最终 WASAPI 客户端令牌。因此，生产者授权、限制捕获引脚实例数和识别音频服务进程都不足以证明某个共享缓冲区只会服务一个 Windows 登录。当前驱动保持捕获缓冲为静音，Host 控制循环也保留不可用状态。 [Windows 用户模式音频组件](https://learn.microsoft.com/en-us/windows/win32/coreaudio/user-mode-audio-components) · [WaveRT 接口](https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/portcls/nn-portcls-iminiportwavert)

启用非静音注入前，必须验证 Windows 音频引擎在目标登录和其他登录同时打开端点时的隔离。分别用 `-UserRelationship DifferentUsers` 和 `-UserRelationship SameUser` 校验不同账户、同一账户的两组测试日志。两组测试都要求 Windows 会话 ID 不同且非零，登录标识不同。还应覆盖切换前已经打开的第二个捕获客户端。授权目标运行 `--virtual-microphone-wasapi tone 600 20`，同时在其他登录运行 `--virtual-microphone-wasapi silence 30` 或确认其设备打开请求明确被拒绝。断开或切换后，再验证原有客户端无法读取新会话的样本。缺少端点、超时或未收到捕获帧不能作为隔离通过的证据。

在专用测试机上，使用 `sign-virtual-microphone-test.ps1` 和已配置的测试证书生成专用包。以 `-WhatIf` 预演 `install-virtual-microphone-test.ps1`，并用 `--virtual-microphone-driver-status` 检查 PnP 状态、版本和发布 INF。启用音频注入后，正向验收可使用 `--virtual-microphone-wasapi tone 600` 核对持续的测试音。升级使用安装脚本的 `-Upgrade` 参数。卸载在确定设备和驱动库条目后使用 `uninstall-virtual-microphone-test.ps1`，完成后复查设备状态。已验证未签名包会被拒绝及未安装状态下可安全预演卸载。有效签名包的安装、升级与卸载仍需在测试机执行。

角色打包可用 `-OpusDirectory build/opus/codec` 将 `opus.dll` 和上游许可随 Host、Viewer 一同分发。随附虚拟麦克风驱动时必须同时提供此参数。Windows Viewer 仅在 x64 进程的程序目录存在编解码库时提议麦克风格式。

发布工程可用 `scripts/package-roles.ps1 -MicrophoneDriverDirectory <目录> -MicrophoneDriverCatalogSha256 <已审核的 SHA-256>` 将微软签名驱动加入 Host 包。源目录须包含 `RelaxDeskVirtualMicrophone.cat`、`RelaxDeskVirtualMicrophone.inf` 和 `RelaxDeskVirtualMicrophone.sys`。打包时使用 SignTool 校验内核签名策略、目录哈希和 INF、SYS 的目录成员关系，并检查签名的 Windows Hardware Driver Verification 用途。Viewer 包不会包含驱动。省略这两个参数即可按原流程打包。

已用 Windows SDK SignTool 验证错误哈希、未签名目录和 Viewer 目标均被拒绝，且未留下暂存目录。通过校验的文件会被现有 Host EXE 打包流程收录。按需安装、升级、卸载和正式签名样本验证仍待完成。

当前 x64 WDK 构建的未签名 SYS、INF、CAT 分别为 20,992、1,977 和 1,468 字节。Inf2Cat 检查报告 0 个错误和 0 个警告。用该 CAT 的实际哈希尝试正式暂存时，SignTool 仍因缺少内核签名拒绝，Host 发布目录内未出现驱动目录。当前用户证书库没有代码签名证书，PnP 状态为 `NotPresent`。

当前 Release 的全量托管测试通过 18,883 项，包含 173 项麦克风协议与生命周期检查，以及实际中转上的固定证书 TLS 和独立控制通道检查。Host 的不可用状态烟测确认刷新状态或请求启用均不会签发票据，画面仍可读取。C# 到 C++ 的 PCM 文件回放通过 109 项检查。

| 验收项 | 当前状态 |
| --- | --- |
| Home、Pro、Server 上浏览器、录音工具和会议软件识别设备 | 虚拟端点及实机验收待完成 |
| Host 无物理声卡或麦克风 | 当前 Server 可枚举到零个真实采集端点。虚拟设备验收待完成 |
| Windows 多用户、MSTSC 断开与快速用户切换 | 需验证第二个用户、同一 SID 的第二个登录和旧代次读端都读不到前一个会话的音频 |
| 连接中开启、切换、拔插、隐私权限撤销及异常退出 | 需在带物理输入设备的机器和已签名虚拟驱动上执行 |
| 弱网、回声、与系统声音和画面同时运行、CPU、增量内存和实际延迟 | 合成帧与循环编解码已有数据。需要真实会话的启用和关闭对照 |
| 首次按需安装、升级、卸载、重启及正式安装包对比 | 需独立驱动包和正式签名产物。目前没有可安装的虚拟驱动 |
| Android 到 Windows | Windows 端验收后实施 |

原生构建脚本使用 Visual Studio C++ x64 工具及 WDK 内核头文件和库。已验证 Microsoft 签名的 WDK NuGet 包 `Microsoft.Windows.WDK.x64 10.0.26100.6584`，将包解压到脚本默认路径，或使用 `-WdkDirectory` 指定 WDK 根目录。脚本产出未签名的 PortCls 驱动二进制及 INF，并运行 WDK InfVerif。INF 为 Windows x64 build 19041 及以上声明独立的根枚举硬件 ID 和采集接口。驱动已连接拓扑和 WaveRT 子设备，捕获流目前只输出静音。音频注入、端点读取隔离、签名和真实安装仍待验证。

使用微软 WDK 布局的 OneCoreUAP 二进制包提取的 `Inf2Cat.exe`，已通过 `-Inf2CatPath` 为脚本列出的 Windows 10、Windows 11、Server 2022 和 Server 2025 x64 目标生成未签名目录，零错误、零警告。目录生成只验证签名前的格式和适用目标。

可用 `-OutputDirectory` 将驱动构建输出到新目录，避免签名输入混入旧构建文件。一次新目录构建生成了 21,504 字节的 SYS、2,309 字节的 INF 和 1,468 字节的未签名 CAT。Inf2Cat 无警告和错误，目录中只有这三份文件。

当前工作区没有 Microsoft 签名的设备驱动包。正式 Windows Server 驱动需要通过 HLK 并由 Microsoft 硬件签名流程签名。客户端与 Server 可统一沿用 HLK 线路。 [WDK](https://learn.microsoft.com/windows-hardware/drivers/download-the-wdk) · [驱动签名选项](https://learn.microsoft.com/en-us/windows-hardware/drivers/dashboard/driver-signing-offerings)

2026-12-05 从提交 `7f46cbd` 重新构建了 x64 `0.1.0.1` 的送签输入。WDK NuGet 的 Microsoft 作者与仓库签名均通过验证，InfVerif 和 Inf2Cat 通过，Inf2Cat 报告零错误、零警告。三件套归档 `RelaxDeskVirtualMicrophone-0.1.0.1-x64-UNSIGNED.zip` 的 SHA-256 为 `FEC66588487CCFAEE73A491FB97E81210C7C0BCE37E83D8578CC85EC73F83442`。本地的 `signing-input.json` 记录了源提交、WDK 哈希和每个文件的字节数及 SHA-256。RelaxPack 的部署预检拒绝了此未签名输入。收到正式签名包后，应使用返回的三件套重新计算摘要，再分别生成 Mixed 和 Self-contained Host 候选。

带测试音的实验室构建会在内核调试输出中记录 `RelaxDesk lab WaveRT attempt`。用记录中的 UTC FILETIME（从 1601 年起的 100 ns 计数）、进程 ID、Session ID 和登录 LUID，与 WASAPI 探针的打开窗口及登录标识对照。记录取自主令牌，只反映 PortCls 回调所在的进程。共享模式下，同一内核流还可能服务多个应用，因此需同时保留两个应用的实际采集日志。

日志核验脚本可接收 `-WaveRtLog <内核调试日志>`，统计每个应用从开始打开到打开完成或被拒绝期间的内核打开事件，并分别统计主令牌及线程模拟令牌的匹配数。实验室正向探测可用 `-ExpectLabToneInObserver` 记录两个应用均读取到 600 Hz 测试音。令牌统计仅用于诊断，隔离判定仍以应用采集结果为准。

在专用测试机上，可用驱动构建脚本的 `-LabTone -OutputDirectory <新目录>` 生成带 600 Hz 固定测试音的原生端点，用现有测试签名流程签名并通过 `--virtual-microphone-wasapi tone 600` 检查 Windows 是否交付样本。测试音不接收 Viewer 数据，并可被能够打开端点的应用读取，因此只能用于探测读取路径和测量端点可见性。实验室 INF 使用保留版本 `0.0.0.1`。切换默认和实验室构建时，先卸载已有驱动，再安装新包。测试签名会保留 `LAB-TONE.txt`，正式打包拒绝带该标记或保留版本的驱动。

本机构建 20348 的只读代码完整性查询返回 `0x2001`，内核代码完整性已启用，测试签名模式未启用。PnP 查询返回 `NotPresent`。没有更改启动设置，也没有安装驱动。端点测试需要独立的合法测试签名环境，或适用于该系统的 Microsoft 签名产物。

`RelaxDesk.Smoke.exe --virtual-microphone-lab-preflight` 可只读检查测试机实际生效的内核代码完整性策略。实验室安装及升级入口在读取安装包前要求测试签名和内核代码完整性同时启用，并要求管理员令牌。本机已实测入口拒绝安装，未执行 PnP 操作。

用 Visual Studio `dumpbin /imports` 实测当前 SYS 的外部模块只有 `portcls.sys`、`ntoskrnl.exe` 和 `HAL.dll`。其中包含 `ExAllocatePool2`，与 INF 申明的最低 Windows build 19041 一致。此检查验证二进制依赖范围，系统版本兼容性仍以真实驱动加载和 WASAPI 端点测试为准。

## 2026-12-05 WASAPI 打开失败定位

### 格式求交复测

Windows 11 家庭版 VM 对照了 A（`1ee262e`，miniport 返回 104 字节的 WAVEFORMATEXTENSIBLE）和 B（`d28b025`，委托 PortCls，独立 KS 探针收到 82 字节的普通 PCM）。两版均通过独立 KS 开流检查，`DeviceFormat` 均为 VT_EMPTY，共享 WASAPI 初始化均返回 `0x88890008`。保留 A。

A 的后续诊断在同一份 ETL 中捕获了 Audio 服务和独立 KS 探针对 Wave pin 1 的求交。两边的 88 字节输入及 104 字节输出逐字节一致。共享模式下，Audio 服务在同线程收到成功的求交结果后 6.8 微秒记录 `DefaultDeviceFormatComputationError`。随后独立探针四次成功打开 pin。本次复测未进入 600 Hz 采样。继续定位时，应检查 Audio 服务如何选择和验证候选格式，以及其后续 KS 调用和返回状态。

Windows 11 家庭版上，端点可枚举并显示为活动状态，但共享模式 `IAudioClient::Initialize` 和 `GetMixFormat` 返回 `0x88890008`，独占模式在 `GetDevicePeriod` 同样失败，600 Hz 录音探针无法进入采集。KS 用户态探针可以打开采集 pin，说明设备接口和引脚本身可用。

从 `build/ks-da7` 的 ETL 可看到音频服务先记录 `RefreshDeviceFormat`，随后在 `DefaultDeviceFormatComputationError` 中失败。失败调用链为 `EffectPack::GetMixFormat` → `EffectPack::RefreshDeviceFormat` → `CEndpointCharacteristics::GetDeviceFormatInternal` → `CEndpointCharacteristics::GetDefaultFormat` → `CEndpointCharacteristics::GetComputedDefaultFormat`，WIL 记录位于 `endpointcharacteristics.cpp:6468`。最终，`GetMixFormat` 的格式校验返回 `AUDCLNT_E_UNSUPPORTED_FORMAT`，因此缺少 `PKEY_AudioEngine_DeviceFormat`（探针读到 `vt=0`），共享模式也就无法建立混音格式。

端点创建阶段的 KS 记录暴露了两个契约问题：

1. 音频服务在 13:37:19 用 64 字节的裸 `KSDATAFORMAT` 探测 `KSPROPERTY_PIN_PROPOSEDATAFORMAT`。该探测只初始化 `FormatSize` 和 `MajorFormat`/`SubFormat`/`Specifier`，`Flags`、`SampleSize` 和 `Reserved` 是未初始化值（ETL 中为 `0x760065` 等）。驱动的裸头分支却要求这些字段为 0，于是返回 `STATUS_NO_MATCH`。音频服务随后虽然读到了 `KSPROPERTY_PIN_MODEDATAFORMATS`，但默认格式计算仍沿用不完整的端点格式能力。
2. 桥接 pin 的 `KSPROPERTY_AUDIOSIGNALPROCESSING_MODES` 返回 `STATUS_NOT_SUPPORTED`。这与 WDK `GetModes` 文档一致（文档以桥接 pin 为应返回 `STATUS_NOT_SUPPORTED` 的例子）；追踪只证明 Windows 查询过该 pin，未证明此返回值导致格式计算失败，因此保持不变。

本次修改：

- `ProposeCaptureFormat` 的裸头探测只校验 `ValueSize`、`FormatSize` 和三个格式 GUID，不再要求调用方未初始化的字段为 0。该放宽只用于格式提议，实际建流仍走完整格式校验。
- `GetModes` 对桥接 pin 保持返回 `STATUS_NOT_SUPPORTED`；采集 pin 报告默认和 RAW 两种模式。`CaptureModeFormats` 处理器已从 automation table 移除，`KSPROPERTY_PIN_MODEDATAFORMATS` 改由 PortCls 根据 pin 数据范围和 `GetModes` 生成。
- `DataRangeIntersection` 继续返回固定的 104 字节 `KSDATAFORMAT_WAVEFORMATEXTENSIBLE`。此前 VM 上 KS 探针已用该格式成功打开采集 pin。

### 2026-12-05 本机验证结果

在本机 Windows 11 家庭版测试模式下安装 lab 驱动并实测：

- 移除 miniport 的 `KSPROPERTY_PIN_MODEDATAFORMATS` 处理器、改由 PortCls 生成后，`--virtual-microphone-wasapi format` 连续三次 PASS（48 kHz、mono、32-bit float、tag 0xFFFE）。
- 共享模式 `tone 600 3` 能打开并采集 600 Hz，`tone_frames=145`、`max_tone_gap_frames=0`；但仍有 8 次 `AUDCLNT_BUFFERFLAGS_DATA_DISCONTINUITY`，tone 判定仍为 FAIL。该问题与格式协商无关，疑似 20 ms 引擎缓冲/唤醒调度导致；继续处理中。
- 以下尝试均未解决 `0x88890008`：`SampleSize=0`、全零 Association、预置 `PKEY_AudioEngine_DeviceFormat`、删除 effect-pack、`Disable_SysFx=1`、拓扑增加 `KSNODETYPE_MICROPHONE` 节点、保留自定义 `MODEDATAFORMATS`。

构建结果：普通包 `RelaxDeskVirtualMicrophone.sys` 为 23,040 字节，实验音包为 29,696 字节；两个输出目录的 INF 均通过 `InfVerif`，`capture_buffer_checks.exe` 的 90 项 PCM 缓冲检查通过，`test-virtual-microphone-format.ps1` 的格式契约检查通过（裸 64 字节探测接受未初始化的 `Flags`/`SampleSize`/`Reserved`，并拒绝错误大小和非 PCM 子类型）。上述修改尚未在装有虚拟麦克风的 Windows 11 家庭版或专用 VM 上复测。验收时应依次确认：

```powershell
./build/microphone/bin/RelaxDesk.Smoke/release/RelaxDesk.Smoke.exe --virtual-microphone-wasapi format
./build/microphone/bin/RelaxDesk.Smoke/release/RelaxDesk.Smoke.exe --virtual-microphone-wasapi tone 600 20
./build/microphone/bin/RelaxDesk.Smoke/release/RelaxDesk.Smoke.exe --virtual-microphone-wasapi raw-tone 600 20
./build/microphone/bin/RelaxDesk.Smoke/release/RelaxDesk.Smoke.exe --virtual-microphone-wasapi exclusive-tone 600 3
```

复测时同时确认 `PKEY_AudioEngine_DeviceFormat` 为 `VT_BLOB`，Windows 音频日志不再出现 `DefaultDeviceFormatComputationError`，并保留 `build/ks-da7` 同类 KS 追踪以比较 `KSPROPERTY_PIN_PROPOSEDATAFORMAT` 与 `DATAINTERSECTION` 的状态。

### 共享模式不连续的复测

本机保留的 `build/capture-buffer.log` 与 ETW 记录了 1920 字节、两个 480 帧 packet（每包 10 ms）。该次共享录音收到 139680 个样本，匹配 145 个检测帧，最长失配为 0 帧，因 8 次不连续而失败。另一次报告为 7 次。移除 packet 约束、将最小周期改为 20 ms、提高探针优先级均未消除故障。向引擎报告双倍缓冲大小曾造成双倍取样。

新的合成测试音构建复用 `scripts/virtual-microphone-lab/KsRequests.wprp` 中的 `EndpointStacks` profile。先在有快照和恢复路径的 Windows 11 家庭版 VM 验证设备启动。随后单独录制每个模式的 ETL，并保留不启用 ETW 的对照，因为追踪开销可能改变调度。

- `CaptureBuffer` 记录引擎请求和实际分配的字节数、packet 数和每包帧数。
- `CaptureNotify` 记录发出通知前采样的 QPC 和累计帧数。用相邻记录检查通知间隔，并查看是否已经跨过一个以上的 packet 边界。
- `CaptureReadPacket` 记录预期和返回的 packet 编号、读包时的累计帧数和 QPC、首样本 QPC 以及 `MoreData`。同一次连续采集内，返回编号大于预期表示驱动跳过了旧 packet。用 QPC 对照通知与读包延迟。若编号连续而 WASAPI 仍报告不连续，再检查 QPC 递增和引擎到客户端的读取路径。

启动完成后，用 `pnputil /enum-interfaces /enabled /class "{6994AD04-93EF-11D0-A3CC-00A0C9223196}" /instanceid "ROOT\RELAXDESKVIRTUALMICROPHONE\0000" /properties` 检查 `Wave` 接口的 `{9404F781-7191-409B-8B0B-80BF6EC229AE},2`。INF 中的键和二进制类型与 WDK 一致，实际启用接口上的属性仍需验证。0.0.0.20 在 `StartDevice` 内枚举并写入 PnP 接口属性后曾挂在设备启动阶段。复测使用外部只读查询，保留可恢复快照。

在目标硬件上，连续运行三次 `RelaxDesk.Smoke.exe --virtual-microphone-wasapi format`，再分别运行 `tone 600 3` 和 `raw-tone 600 3`（沿用相同的可执行文件和选项前缀）。共享录音验收仍要求 `discontinuities=0`、至少 50 个匹配帧、最长失配不超过 25 帧且输出 `result=PASS`。新增追踪尚未经过设备启动和录音实测。

VMware Windows 11 家庭版 Build 26300 的基线复测使用已安装的 `0.0.0.1`（`oem9.inf`）。PnP 状态为 OK、错误码为 0，驱动服务为 Running。在已登录的交互式会话执行三次 `format`，均在 `IAudioClient.GetMixFormat` 返回 `0x88890008`，退出码为 1。`tone 600 3` 和 `raw-tone 600 3` 均在 `IAudioClient.Initialize` 返回同一错误，尚未进入采样。原驱动已导出到客体用户目录的 `RelaxDesk-Driver-Rollback-001`。

经授权在客体内信任实验签名，验证目录签名为 Valid 后安装 `nomode-lab` 的 `0.0.0.14`（`oem11.inf`）。设备即时启动，无需重启。测后 PnP 状态仍为 OK、错误码为 0，驱动服务为 Running。交互式会话中的 `format` 连续三次 PASS（48 kHz、单声道、32 位、`0xFFFE`）。两个音调探针均成功初始化并采到 600 Hz，仍因不连续判为 FAIL。

| 客体探针 | 通知 | 样本 | 不连续 | 匹配帧 | 最长失配 | 结果 |
| --- | ---: | ---: | ---: | ---: | ---: | --- |
| `tone 600 3` | 279 | 135840 | 16 | 141 | 0 | FAIL |
| `raw-tone 600 3` | 283 | 135360 | 18 | 141 | 0 | FAIL |

客体日志位于用户目录的 `RelaxDesk-Wasapi-Validation\wasapi-014.log`。

### VMware packet 追踪与定时器修复

带追踪的 `0.0.0.15`（`oem12.inf`）在同一 VM 启动成功。完整 ETW 下，`format` 三次 PASS，共享和 RAW 分别报告 16 和 14 次 WASAPI 不连续。WaveRT 在两条路径各跳过 14 个 packet。跳号时，引擎在最近一次通知后约 1–3 帧即读包，但两槽缓冲已开始覆盖最旧的 packet。平均通知间隔分别为 504.09 和 503.43 帧，高于协商的 480 帧，延迟逐次累积。共享录音的 WASAPI 不连续计数高于驱动跳号数，追踪没有解释每一次客户端不连续。

`0.0.0.16`（`oem13.inf`）改用单次高分辨率定时器。每次回调按采集时钟的帧数和分数余量计算下一个 packet 边界，并在有完整未读 packet 时通知。缓冲仍为两个 480 帧 packet。两条路径的平均通知间隔降到 480.02 和 480.09 帧，各有 302 个连续读包，零跳号。两个版本都在有快照的 VM 中即时启动，未重启。

| `0.0.0.16` 探针 | 关闭 ETW | 完整 ETW |
| --- | --- | --- |
| `format` | 两组各连续 3 次 PASS | 连续 3 次 PASS |
| `tone 600 3` | 4 次 PASS，每次零不连续、150 个匹配帧、最长失配 0 | PASS，零不连续、150 个匹配帧 |
| `raw-tone 600 3` | 4 次 PASS，每次零不连续、150 个匹配帧、最长失配 0 | 首次 1 次不连续、114 个匹配帧而 FAIL，驱动编号连续。复测 PASS，零不连续、151 个匹配帧 |

同样的严格判据用于所有运行。完整 ETW 下首次 RAW 的单次客户端不连续尚未定位。原始 ETL、XML 和探针日志保存在本地 `build/vm-ssh/trace015` 与 `build/vm-ssh/trace016`。普通包和实验音包均通过 WDK 构建及 INF 验证，92 项缓冲检查和格式契约检查通过。物理机未安装或运行本次构建。

### RAW 客户端不连续复查

在同一台 VMware Windows 11 家庭版 Build 26300 上保留 `0.0.0.16`，交替执行三组完整 `EndpointStacks` ETW 与无 ETW 的 `raw-tone 600 3`。诊断探针通过 `RELAXDESK_WASAPI_PACKET_LOG` 指定 CSV，采集期间只在内存中记录读取起止 QPC、设备位置、WASAPI QPC 时间、帧数和原生标志，在采集结束后保存，不保存音频内容。相同的严格判据用于两组。

| 对照 | 三轮 WASAPI 不连续 | 样本数 |
| --- | --- | --- |
| 完整 ETW | 0、0、1 | 144960、107040、143040 |
| 无 ETW | 0、0、1 | 144960、144480、143520 |

完整 ETW 的复现轮记录了 301 个连续 WaveRT 读包，客户端约 118.6 ms 未开始下一次读取，随后取出积压数据。客户端读完以设备位置 102240 开始的 960 帧后，下一个缓冲从 104160 开始，留下 960 帧空洞，并带原生 `AUDCLNT_BUFFERFLAGS_DATA_DISCONTINUITY`。`CaptureReadPacket` 显示音频引擎在这段空洞对应的 WaveRT packet 214、215 上均已成功读包。无 ETW 的复现轮在一次约 83.5 ms 的读取间隔和约 27.8 ms 的下一次读取之后也出现积压，随后原生 WASAPI 缓冲报告 480 帧空洞及同一标志。

这两次复现将丢失定位到音频引擎向 WASAPI 客户端交付的缓冲段。客户端读取停顿先于丢帧，完整 ETW 不是必要条件。现有数据无法区分读取停顿源于等待事件还是客户端线程调度，也无法对缺少客户端包元数据的历史首跑作逐包归因。两次出现不连续的运行均为 FAIL。复查原始日志保存在本地 `build/vm-ssh/raw-diagnostics`。

### RAW 读取线程调度复查

诊断探针新增同名 `.waits.csv`，记录 Windows 线程 ID、QPC 与 UTC 锚点及每次事件等待的开始、结束和返回结果。使用 `EndpointStacks` 并采集 `ReadyThread` 和 `CSwitch`，用同一时钟对齐应用等待与内核调度。在未修改应用缓冲和调度的对照批次里，线程 8472 一次等待持续 47.48 ms。线程约在 9.88 ms 时进入就绪队列，在 47.44 ms 时切回 CPU，约 37.56 ms 消耗在就绪后等待调度。该轮录音通过，另两轮也观测到约 28–32 ms 的就绪后延迟。八轮普通对照和八轮限时 CPU 负载对照均未再出现丢帧，因此历史失败的线程状态无法逐次确认。

事件驱动的共享麦克风客户端现在加入 MMCSS 的 `Audio` 任务，在拥有该音频端点的 STA 上注册并在释放端点时撤销。应用侧 WASAPI 缓冲请求从 100 ms 增加至 250 ms，以承接短时调度停顿。读包仍由现有捕获事件触发，WaveRT 缓冲与设备周期沿用原值。单次读包的上限受实际分配的客户端缓冲约束，音频包的原生不连续标志仍参与严格判定。

修复后在 VM 交替跑完六组完整 `EndpointStacks` ETW 与无 ETW 的 `raw-tone 600 3`。12 轮均确认 MMCSS 注册成功，实际客户端缓冲为 12000 帧。两组均为 6/6 PASS，所有运行的 `discontinuities=0`，采到 143520–144000 个样本、149–150 个匹配帧，最长失配均为 0。驱动仍为 `0.0.0.16`。

同一修复版探针补跑三次 `format`，均为 PASS（48 kHz、单声道、32 位、`0xFFFE`）。共享模式 `tone 600 3` 为 PASS，通知 299 次，采到 144000 个样本，`discontinuities=0`，匹配 150 帧，最长失配 0 帧。已取回并校验 12 份 RAW 探针日志、24 份包和等待时间 CSV、6 份完整 ETL 以及共享回归日志，保存在本地 `build/vm-ssh/raw-scheduler-fixed-artifacts`。该构建仅在 VM 验收。

### 20 秒录音回归

2026-12-05，在有快照的 VMware Windows 11 家庭版虚拟机（Build 26300）中，使用驱动 `0.0.0.16` 和同一修复版探针，顺序运行共享和 RAW 各一次。两项都以 `discontinuities=0` 通过，退出码均为 0。

| 模式与命令 | 通知数 | 样本数 | 不连续次数 | 匹配帧 | 最长失配（帧） | 结果 |
| --- | ---: | ---: | ---: | ---: | ---: | --- |
| 共享 `tone 600 20` | 1999 | 959520 | 0 | 999 | 0 | PASS |
| RAW `raw-tone 600 20` | 1999 | 959520 | 0 | 999 | 0 | PASS |

已取回并核验完整日志 `build/vm-ssh/raw-scheduler-fixed-artifacts/20second-regression.log`。
