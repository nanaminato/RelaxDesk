# Windows x64 Avalonia 预览与阶段一对照

[迁移计划](../design/AVALONIA-DESKTOP-VIEWER.md) · [功能对照基准](../guides/VIEWER-UI.md)

**阶段一未通过验收。** 保留 WPF 默认入口、安装包和回退路径。独立预览仅针对 Windows x64。未改 Host、Relay、协议或 Android 实现。

## 运行

在有交互桌面、Windows x64、.NET 11 SDK 和 Python 3 的机器上，从仓库根目录运行。以下发布均依赖框架。实测 SDK 11.0.100，Avalonia 12.1.4。

~~~powershell
dotnet build src/RelaxDesk.Host -c Release
dotnet build src/RelaxDesk.Smoke -c Release
dotnet publish src/RelaxDesk.Viewer -c Release -r win-x64 --no-self-contained -o build/B
dotnet publish src/RelaxDesk.Viewer.Desktop -c Release -r win-x64 --no-self-contained -o build/C
./build/C/RelaxDesk.Viewer.Desktop.exe
~~~

选择局域网直连，填写 Host 地址、端口和登录信息。用可信渠道核对完整 SHA-256 指纹，再由 Host 批准。保存电脑会保留用户名、目标、已核对的指纹，并在当前 Windows 用户下为此记录建立独立的 CNG 签名密钥。首次登录未保存时使用临时密钥。TOTP 中的「请求主机记住此设备」默认关闭，仅对能够保留设备身份的连接显示。移除电脑时清理本地信任、相关密码和密钥。若要撤销 Host 侧授权，还需在 Host 管理受信任设备。设备库与 WPF 分开。剪贴板默认为关闭，勾选后本次连接可双向同步文字、HTML、图片，可能覆盖本机内容。请用测试账户验证。

### 设备库壁纸

设备库中的「保存已连接电脑的壁纸缩略图」默认关闭。开启后，仅对已保存或本次选择保存的电脑，在 Host 协商支持并通过验证时请求 JPEG 壁纸。登录接续画面不产生缩略图。缓存保存在独立的 Wallpapers 目录，进入列表可见区域才加载。关闭功能会清理所有记录的缩略图，移除电脑也会删除对应缓存。已验证回环会话传输合成 JPEG、拒绝超限尺寸及错误摘要、撤权和关闭后的迟到写入。未采集用户真实壁纸。自动桌面截图、手动截图模式与 WPF 的完整对照仍待完成。

### 密码、接管和登录接续

默认只在内存中使用密码。勾选保存电脑后，可额外选择「登录成功后将输入的密码保存到 Windows」。成功验证后才写入当前用户的 Windows 凭据管理器。再次选择该电脑并留空密码即可使用，编辑框不会回填。单独删除密码可保留设备身份。更换用户名可以临时登录，替换已保存的账号前先删除原密码。凭据不可用时可手动输入，设备 JSON 不保存明文。自动恢复时如发现正在使用的已保存密码或信任已撤销，将终止恢复。

首次主动连接遇到已占用的 Viewer 或 Windows RDP 会话时，会提示接管影响并要求确认。自动重连不请求接管。Host 允许从登录界面接续时，使用其签发的授权、已核对的指纹、相同设备签名密钥及原认证路径。等待用户桌面期间按 Core 规则限时重试。登录界面结束后销毁原生视频子窗口，再创建下一会话的子窗口。

- db36e42a、b9bb9dfa 的隔离测试覆盖临时和持久签名密钥、取消登记、跨主机和账号隔离、凭据轮换与删除、过期写入拒绝，以及设备文件和备份明文检查。仅使用随机测试项。
- 88d52176 的 B、C 共用回环 TLS 模拟 Host，测试登录画面、连接中断、用户桌面尚未就绪、重新认证、附件权限、输入以及被接管后停止。C 另测从凭据管理器读取模拟密码、仅登录后结束、错误授权拒绝、子窗口换代及退出释放。未操作真实登录界面，未实测服务、UAC、RDP 断开、弹窗确认、真实 TOTP 或 Relay 接续。

### 访客直连与 ICE

两端通过 ViewerGuestRoute 查询目录策略。仅直连的访客使用 libjuice ICE 与 QUIC 可靠流，在流内继续执行 Host TLS、设备证明、密码和审批。按已有 WPF 行为，此时会话使用可靠流模式，访客连接失败不会在该次连接中改用普通 Relay 流。已保存设备的普通目录连接可以使用 Core 已验证的内存直连缓存。首次连接仍要核对主机指纹。

在已有经过验证的 Windows x64 原生依赖时，可以同时启用 ICE 和 Opus。只发布基础项目不包含这两项。请为不同依赖组合使用独立的空输出目录。

~~~powershell
$ice = (Resolve-Path build/ice-libjuice-windows).Path
$opus = (Resolve-Path build/opus/codec).Path
if ((Get-FileHash "$ice/juice.dll").Hash -ne (Get-Content "$ice/libjuice-build.json" -Raw | ConvertFrom-Json).dll) { throw "ICE hash mismatch" }
dotnet publish src/RelaxDesk.Viewer.Desktop -c Release -r win-x64 --no-self-contained -o build/guest/C "-p:DesktopIceDirectory=$ice" "-p:DesktopOpusDirectory=$opus"
dotnet build/guest/C/RelaxDesk.Viewer.Desktop.dll --guest-direct-contracts
~~~

779cad73 的组合包通过回环 ICE 提名、可靠流签名、固定证书 TLS、独立附件内容与数据报测试。测试使用包内 juice.dll，拒绝环境变量覆盖。核对了运行库、libjuice-build.json 和 libjuice-LICENSE，libjuice 版本为 9924b454794e00237192c799b7d07d9c7b00af2e。此处数据报验证底层传输能力，访客视频仍走可靠流。真实目录策略、访客信令、授权与跨网 NAT 穿透待验。Standard 在检测到库时运行此契约，Final 要求执行。

### 可选麦克风

仅当发布目录有可用的 opus.dll 时才通告麦克风能力。准备好仓库的 Opus 构建产物后可另行发布。保留原始 A/B/C 对照包的依赖组合。

~~~powershell
$opus = (Resolve-Path build/opus/codec).Path
dotnet publish src/RelaxDesk.Viewer.Desktop -c Release -r win-x64 --no-self-contained -o build/mic/C "-p:DesktopOpusDirectory=$opus"
dotnet build/mic/C/RelaxDesk.Viewer.Desktop.dll --hwnd-contracts
~~~

发布会将 OPUS-COPYING.txt 放入 ThirdParty。麦克风默认关闭，需主动点击「启用麦克风」并取得 Host 授权，使用默认输入端点。可调整增益、静音或停止。每次连接独立，解锁或重连后不会自动重启。WPF 和 Avalonia 共用请求、响应校验、Opus 采集和自适应码率处理。

WPF 工具栏与 Avalonia 子窗口测试均通过合成 Windows 会话通知的撤销、解锁及解绑检查。TCP/TLS 和 UDP 视频会话均在 Host 不可用状态查询后继续完成切屏、模拟输入和上传。未采集真实音频，未验证虚拟驱动、实际授权成功、热插拔、真实锁屏及长时同步。Avalonia 会话工具栏在 Host 支持麦克风时显示输入设备菜单，每次打开异步刷新，可选择系统默认或指定端点，不跨会话保存，也不会因选择而开始采集。--hwnd-contracts 用模拟端点覆盖选择、移除、枚举拒绝及跨会话迟到结果。物理切换和采集中热插拔仍待验证。

### 文件传输

连接获批后，按 `Ctrl+Alt+Home` 打开会话菜单，选择「文件传输」。文件操作需要 Host 同时授予文件传输和文件剪贴板权限，不要求开启自动文字同步。

- 发送文件或目录时，在本机选择最多 128 个名称不重复的项目。上传全部成功且远端剪贴板版本未改变时，Host 才发布本次选择。请在远端目标目录粘贴。传输过程中可取消。
- 接收时，先在远端资源管理器复制所需文件或目录，再选「接收远端已复制的文件或文件夹」和本机保存位置。每次新建独立子目录，不合并旧目录。取消时保留已完成的文件。
- 使用原有 WindowsFileRoot、FileTransferQueue 和按视频码率计算的限速。显式收发不读取本机文件剪贴板，不列举对端任意目录。复制通知不会自动下载。当前临时文件选择不支持断流续传。
- 隔离管道测试通过真实 FileTransferServer 检查中文目录、空目录、内容一致、重复接收、重名拒绝、剪贴板变动、取消和撤权。TCP/TLS 和 UDP 视频会话均通过合成 Host 附件上传校验，UDP 用例另断言视频和文件均为 DirectQuic，控制为 DirectTcp。WPF unified-session 夹具验证了自动双向复制。真实双机资源管理器、并发交互延迟和断流仍未验收。

## 实现与差距

| 项目 | 当前证据与待办 |
| --- | --- |
| 1A 共享 | 两端共用 Windows 原生子窗口、输入翻译、指针、媒体读取、保留帧 GPU 输出、控制写入、心跳、乱序及部分恢复策略。WPF 的 ConnectionAttemptRunner、控制循环及部分解码呈现编排仍独立。尚未证明所有反馈次数、抢占及过期回调等价 |
| 1B 连接 | 合成回环 Host 在 TCP/TLS 和 UDP 下分别通过密码、指纹、设备证明、审批、模拟键盘、切屏期间拒绝输入、恢复输入与断开。TCP 另测拒绝指纹、拒绝审批、等待审批时取消，均未呈现或接受输入。实际双机 LAN、接管后不抢回仍待测 |
| 1B 图形 | 真实子 HWND、调整大小、销毁、按键路由通过。H.264 GPU 和兼容显示均有冒烟记录。合成会话通过最小化停止呈现和输入、还原后恢复。仍需验证设备丢失、重连快照、旧画面清除、长时资源回收与混合 DPI |
| 1C 设备 | 本地搜索、历史排序、指纹变化、撤销、过期写入、跨 Relay 目录隔离已有实现，其中信任存储有自动化。TOTP、Relay 激活和设备 ID 查询、自动重连待联机验证。Relay 管理已接入，首次信任和激活通过 HTTPS 回环验证。兼容显示的截图缩略图已接入。五语言资源及构造测试已接入。访客已接入，待跨网实测。无人值守接续仅有合成验证 |
| 1C 操作 | 已接入切屏、全屏、缩放、画质、文字发送、统计、系统音频和可选剪贴板。组合键菜单复用 15 组 Core 定义，TCP 和 UDP 均已验证切屏后 Alt+Tab 四个模拟输入事件到达。同画布三窗口裁剪、负坐标映射及窗口退出已有合成测试。超大桌面独立视频通道仍缺。未实测物理 IME、负坐标、拖动、音频热插拔、同步和 Windows Shell 双向粘贴 |
| 1C 发布 | 尚未验证干净安装、升级、卸载、第三方声明及原生依赖完整性。保留现有 WPF 包，退出预览后可直接运行 WPF |

## 自动化复跑

~~~powershell
dotnet run --project src/RelaxDesk.Tests -c Release
dotnet run --project src/RelaxDesk.Android.Tests -c Release
python scripts/test_compare_viewer_samples.py
foreach ($mode in 'hwnd','keyboard','input-ui','display-pointer-input','reconnect-view','reconnect-gpu') {
    dotnet build/B/RelaxDesk.Viewer.dll "--$mode-contracts"
    if ($LASTEXITCODE) { throw $mode }
}
$viewer = 'build/C/RelaxDesk.Viewer.Desktop.dll'
$fixture = 'src/RelaxDesk.Host/bin/Release/net11.0-windows/RelaxDesk.Host.dll'
dotnet $viewer --hwnd-contracts
dotnet $viewer --library-contracts
dotnet build/B/RelaxDesk.Viewer.dll --signin-handoff-contracts
dotnet $viewer --signin-handoff-contracts
dotnet $viewer --file-contracts
dotnet build/B/RelaxDesk.Viewer.dll --unified-session-contracts $fixture build/wpf-files
dotnet $viewer --session-contracts $fixture
dotnet $viewer --session-udp-contracts $fixture
dotnet $viewer --session-recovery-contracts $fixture
./scripts/benchmark-viewer-cycles.ps1 -AvaloniaViewer build/C/RelaxDesk.Viewer.Desktop.exe -OutputDirectory build/cycles-new
~~~

会话测试只传入本仓库编译的 Host。测试创建临时身份和目录，仅在回环地址启用 test-displays。自动审批只面向该子进程，不向物理桌面注入按键。Core 曾通过 47697 项检查，Android 托管测试、七项比较脚本测试及上列窗口契约通过。未覆盖 Android 真机安装和连接。

## 软件输入到提交

先按仓库 Windows 原生库构建流程重新生成 x64 Release 的 RelaxDesk.Native.dll，再从相同代码和原生库发布 B、C。旧包不带标记读取接口。使用独立的交互桌面，让测试窗口保持前台，测试期间不要操作键鼠。脚本依次向测试进程自己的视频子 HWND 发送 F7/F8 按下和释放，不向系统注入输入。

~~~powershell
$pair = @{SharedWpfViewer='build/B/RelaxDesk.Viewer.exe'; AvaloniaViewer='build/C/RelaxDesk.Viewer.Desktop.exe'}
./scripts/benchmark-viewer-input.ps1 @pair -OutputDirectory build/input-new
python scripts/test_compare_input_markers.py
~~~

- 测试端只监听回环，使用临时身份、固定证书、TLS 控制通道和 1280×720 的 60 Hz 合成 H.264 画面。测试按键到达后，测试端在画面上更新 8 位序号及其按位反码。下一次按键需要等上一次按键已释放、图像被识别并成功提交，间隔按确定性序列变化。
- T0 取自进入原生窗口消息处理前，T1 在首次成功 GPU 提交返回后立即采样。两者均取自同一 Viewer 进程的 Stopwatch。仅测试模式读取 NV12 中 256×2 的区域，每个有效提交对应 768 字节图像数据，不含驱动行对齐。D3D11 以非阻塞 Map 检查结果，随后用像素中的序号回配时间戳。读回耗时不计入当帧 T1。此数据未覆盖真实键盘硬件、屏幕发光、物理双机或用户网络。
- 每端预热 10 次，正式记录 100 次。按 input_sample 的序号、起止时刻及帧号复核，取排序后的第 95 项。先交替执行三对，有波动或超界再增至六对。C−B 上限为 5 ms。无响应、乱序、重复输入、超时、失焦或读回异常不能算成功。

## 连续会话

~~~powershell
./scripts/compare-windows-viewers.ps1 -Profile Soak -AvaloniaViewer build/C/RelaxDesk.Viewer.Desktop.exe -OutputDirectory build/soak-new
~~~

默认持续两小时。可在独立 Soak 命令加 `-SoakSeconds 20` 检查夹具，短测只给出 INCONCLUSIVE。Final 在 100 次循环通过后另跑两小时，不接受缩短时长。测试使用本机合成显示器、临时设备和授权目录，经真实 TCP/TLS 连接，检查主进程和 Host 进程身份、连续提交、硬解、回读、退出释放和运行前后哈希。观察每十秒的进程专用内存、工作集、CPU、线程、GDI、USER、句柄与原生计数。连续运行完成仍需判断趋势和补测弱网、真实硬件与安装回退。

## 性能复跑与结果

A 使用 98cec6804e007cb68fb7aa710a7934718a36b1bd。在该提交的独立工作树执行上述 WPF 发布命令，将输出改为主工作树 build/A，保留依赖与哈希清单。当前机器原始清单在 build/A.json。不要用 B 覆盖 A。每次使用新的输出目录。

~~~powershell
$pair = @{
    SharedWpfViewer = 'build/B/RelaxDesk.Viewer.exe'
    AvaloniaViewer = 'build/C/RelaxDesk.Viewer.Desktop.exe'
}
./scripts/compare-windows-viewers.ps1 @pair -BaselineViewer build/A/RelaxDesk.Viewer.exe -Profile Standard -OutputDirectory build/abc-new
./scripts/benchmark-viewer-replay.ps1 @pair -Rounds 3 -OutputDirectory build/replay-new
~~~

Quick 运行窗口、输入、信任、凭据、登录接续、文件、TCP 登录契约及单轮固定收帧预算 GPU 场景。Final 额外运行 100 次连接与关闭。Standard 和 Final 增加 UDP 会话与传输恢复、三端三至六轮 GPU 对照以及独立的 B/C 配对回放。每个片段先跑三轮，仅有波动或超界的片段加至六轮。静态不比较 FPS，按应呈现帧数重新计算掉帧率差，阈值为 0.2 个百分点。即使传 Final 也不具备发布资格。检查 report.json、rounds.csv、summary.md 和各轮日志。INCONCLUSIVE 对应脚本退出码 2。回放输出在 replay/replay.csv 和各场景的 comparison JSON。第二条命令可单独执行回放。提交延迟只统计收帧至本地提交，不表示显示器发光或用户输入响应时间。

- 50f9d89c 对应 build/abc-marker-01 与 build/marker-pairs-02。Quick 八组契约通过，A/B/C 各收 120 帧，提交 117、117、118 帧，提交 P95 为 1.03、1.09、1.19 ms，帧间隔 P95 为 37.42、37.42、38.66 ms，单轮 C−B +1.24 ms，整体 INCONCLUSIVE。另跑软件输入到提交，三组 B/C 的 P95 分别为 22.0649/21.2249、20.5336/21.2974、21.4911/21.5664 ms，600 次正式响应无超时、丢失、重复或整帧回读，三组均达标。比较器测试 13 项通过。此前开发包 build/soak-check-01 的 20 秒短测共三次采样，连续提交且退出归零，时长不足，未作为稳定性通过证据。
- 779cad73 实现、5c79990b 文档版本对应 build/abc-guest-standard-01。11 组契约、六轮固定预算共 18 次以及三类独立回放各三对通过单项执行检查。B−A 解码 P95 +0.04 ms，C−B 解码 P95 −0.06 ms，提交 P95 +0.10 ms。帧间隔 P95 中位差 +0.09 ms，因基线波动无结论。FPS、CPU 仍无结论。三类配对回放判定 PASS。第一轮动态 WPF 开始约四秒与新版测试原生库编译重叠，未更换运行中的包，保留样本作为诊断。此版本未含标记测试，整体 INCONCLUSIVE。
- 779cad73 对应 build/abc-guest-01。C 带 ICE 和 Opus。Quick 八组契约通过，A/B/C 各收 120 帧，提交 117、117、118 帧，提交 P95 分别为 1.08、1.22、1.17 ms，帧间隔 P95 分别为 38.22、37.83、41.87 ms。单轮 C−B 帧间隔 +4.04 ms 超界，需多轮复核，整体 INCONCLUSIVE。另测 UDP 直连及 TCP 恢复 QUIC 成功。
- 88d52176 对应 build/abc-handoff-01。Quick 八组契约通过。A/B/C 各收 120 帧，提交 116、116、117 帧，提交 P95 分别为 1.12、1.09、1.25 ms。整帧回读为零。总体 INCONCLUSIVE。
- 616d8483 对应 build/abc-resume-01。Quick 单轮 A/B/C 各收 120 帧，提交 117、118、118 帧，提交 P95 为 1.05、1.20、1.86 ms。C−B +0.66 ms，需多轮复核。总体 INCONCLUSIVE。另跑 TCP、UDP、恢复契约通过。在 UDP 会话中直接模拟暂停和恢复，验证暂停期间禁止提交、恢复后收到新帧并提交才允许输入。未操作 Windows 安全桌面。
- 7849b35b 对应 build/abc-route-01。Quick 单轮 A/B/C 各收 120 帧，提交 115、117、118 帧，提交 P95 分别为 1.07、1.11、1.07 ms，整帧回读为零。总体 INCONCLUSIVE。另跑 UDP 契约，确认从 8 Mbps 切至手动 4 Mbps 再恢复自动 8 Mbps，每次等待新一代画面就绪。接入 Core 自动画质、Relay 预算和文件限速，仍需弱网实测。
- 862677db 对应 build/routes。合成测试仅在首次 UDP 建连注入失败，确认 TCP 提交 139 帧并恢复 QUIC 提交至少 5 帧。WPF GPU 与位图切屏、重连、键盘及输入契约通过。未验证公网 Relay。
- 64281c38 与 862677db 分别对应 build/cycle-100-01、build/cycle-100-02。每轮连接新合成 Host、创建额外窗口、最小化恢复、切屏、上传、断开并关闭。两组各 100 轮，逐轮跟踪的窗口、渲染器、解码器、帧和回调均归零。显式释放测试进程重定向管道后，进程句柄首尾十轮均值差从 +94.2 降至 +12.6，后组 GDI 均值保持 22，专用内存均值仍增加 39.0 MiB。版本间还有传输变更，不能单独归因或排除泄漏。
- 2776b9bf 对应 build/abc-standard-replay01。Standard 六轮固定预算共 18 次通过，B−A 解码 P95 +0.05 ms，C−B 提交 P95 +0.04 ms。C−B 帧间隔 P95 −0.145 ms，波动未达到判定条件。静态、滚动、动态各三对同码流回放均通过，动态六次均提交 3599/3600 帧。总体 INCONCLUSIVE。此结果早于多窗口和网络调整。
- 69da044f 对应 build/abc-files-mic，使用扩展编排前的固定预算场景。六轮共 18 次单项通过，C 相对 B 提交 P95 +0.015 ms，解码 P95 +0.04 ms。FPS、CPU、帧间隔无结论。测试期间比较器新增回放分支，固定预算算法未改，本轮仅作诊断。
- aa4e5965 对应本机 build/abc-session。Standard 扩展到六轮，每轮 A/B/C 顺序轮换，每端收 120 帧，18 次单项均通过。B 相对 A 解码 P95 配对中位差 −0.025 ms，CPU 无结论。C 相对 B 解码 P95 +0.035 ms，提交 P95 +0.025 ms，CPU、FPS 和帧间隔无结论。总体 INCONCLUSIVE。
- fff25920 对应 build/abc-clipboard。新增统计和可选剪贴板后 Quick 单轮 A/B/C 分别提交 117、117、118 帧，各收 120 帧，整帧回读均为零。未开启剪贴板同步。早期 60 帧试跑 B 仅提交 53 帧，未达 90% 门槛。
- 较早版本单轮 1080p60 同哈希回放如下。静态及滚动来自 build/fixed-01，动态改用全屏移动色带后重测于 build/fixed-motion-02。仅作可行性记录。最终版本仍需多轮复测。

| 场景 | B 提交 | C 提交 | B 提交 P95 ms | C 提交 P95 ms |
| --- | ---: | ---: | ---: | ---: |
| 静态 30 秒 | 1797/1800 | 1798/1800 | 0.8842 | 0.8895 |
| 滚动 60 秒 | 3598/3600 | 3599/3600 | 0.9337 | 0.9044 |
| 动态 60 秒 | 3599/3600 | 3598/3600 | 0.9195 | 0.8676 |

本地 build 目录未提交。尚缺完整稳态场景、弱网、两小时稳定性、真实双机与发布回退证据。不可据此判定 WPF 废弃。

### 连续会话资源趋势

`python scripts/analyze_viewer_soak.py build/soak-50f9d89c-01/soak.log` 可独立复查日志。新启动的 Soak 自动将分析结果和原始日志 SHA-256 写进报告。忽略前 10 分钟预热，按完整 10 分钟窗口计算中位数，保留全程峰值。若末窗高于首窗且至少 75% 相邻变化为正，列入 growthReview 并保留 INCONCLUSIVE。这是筛查阈值，仍需结合进程、原生资源归还和 GC 记录判断泄漏。缺失采样、进程替换、只有收帧没有提交和硬解退化均不能作为有效连续样本。运行 `python scripts/test_analyze_viewer_soak.py` 验证。

### 弱网代理饱和校验

运行 `dotnet run --project src/RelaxDesk.Smoke -c Release -- --media-link-contracts`。用真实回环套接字并发传输，按 TCP 与 UDP 核对共享计费、等待时间、转发量、主动丢包、队列溢出及撤销后的计费停止。QueueMs 是累计排队时间，包含前序包受限速产生的等待。固定种子 8402 的一次运行中，B 档 1.387 秒计费 349000 字节，UDP 丢弃 1/100，C 档 1.962 秒计费 194000 字节，UDP 丢弃 6/100，两档溢出均为零。仅验证代理，不计入 Viewer 弱网体验通过项。

### 真实 Windows Viewer 弱网对照

使用 PowerShell 7.4 以上，先按前文发布同提交的 WPF、Avalonia 和原生依赖，准备 Host、Smoke 的 Release 输出。以下为两种独立运行方式，选择新目录，禁止把两种运动负载合并计分。

```powershell
$apps = @{
    WpfViewer = 'build/B/RelaxDesk.Viewer.exe'
    AvaloniaViewer = 'build/C/RelaxDesk.Viewer.Desktop.exe'
}
./scripts/benchmark-viewer-network.ps1 @apps -NetworkProfile B,C,outage,files -OutputDirectory build/network-small
./scripts/compare-windows-network.ps1 @apps -OutputDirectory build/network-chart
python scripts/test_analyze_viewer_network.py
python scripts/test_compare_viewer_network.py
```

第一条使用原协议测试的 test-window-resolution 小方块移动源做单轮诊断。加 `-Chart` 选择 test-clipboard-files 已有的滚动图表，使用办公预设对应的 6% 冗余预算。第二条及 Final 使用图表连续运动负载，先跑饱和校验，再依次对 B、C、outage 和 files 做三轮交替配对。仅数值波动或越界时追加三轮。出现功能失败保留结果，缺少覆盖证据则不判通过。调用 `python scripts/compare_viewer_network.py B build/network-chart/B-1 build/network-chart/B-2 build/network-chart/B-3` 可复核同一档位。报告仅对相同产物和脚本、交替顺序与原始日志哈希一致的样本做比较。画质、文件进度及原始 WPF 回归复核仍为单独的门槛。

两端通过各自正常登录入口连接测试 Host，使用临时口令、证书指纹、设备证明和显式测试批准。只允许回环端点。以第一次成功呈现为起点，正常 12 秒、故障 45 秒、恢复 42 秒。B 档 2 Mbit/s、60 ms、2% 丢包，C 档 800 kbit/s、100 ms、5% 丢包。UDP 下行施加延迟和丢包，与 TCP 媒体备用通道共享预算。控制和文件按实际选路记录，不假设所有通道具有相同延迟。outage 在故障段丢弃全部 UDP 下行。files 按 B 档并发上传随机 4 MiB 文件到授权临时目录，每秒取队列进度并在接收端核对 SHA-256。仅测会话队列，不覆盖 Shell 复制粘贴。

每个 weak_phase 记录实际提交的帧序号、传输、分辨率、协商档位、压缩载荷、关键帧、有效心跳及中继前后计数。冻结包含区间两端。mediaBps 只含成功提交帧的压缩数据，原始转发字节另列。覆盖筛查要求媒体转发量和故障计费分别至少覆盖相应提交载荷的 80%，允许跨边界缓冲，非全断场景至少有 100 个延迟包，实测平均排队时间不得低于设定值减 2 ms，主动丢包比例按 1.5 个百分点或四倍二项标准差中较大者检查，队列溢出单列且阻止通过。持续 11 秒无提交或无控制回显标记失败。对照使用设计文档中的弱网相对容差。

#### 首轮诊断记录

下列诊断与旧包的稳定性观察有重叠，部分单项探测也并发执行，不能用于最终授予资格。

- build/network-pair-01 为 ac445eae 对应的小方块单轮。B 档故障段 WPF 和 Avalonia 分别提交 690 和 741 帧，最长冻结 823 和 527 ms。C 档两端都有 UDP 丢包且均未出现 TCP 提交，判 FAIL，控制 RTT P95 分别为 147.59 和 215.06 ms。独立的原协议命令 `dotnet run --project src/RelaxDesk.Smoke -c Release --no-build -- src/RelaxDesk.Host/bin/Release/net11.0-windows/RelaxDesk.Host.dll --quic-adaptive-quality C smoothness --auto` 同样失败，故障段 71 个主动丢包、1067 个 UDP 帧和 0 个 TCP 帧。原始证据在 build/weak5/protocol-c.log 与 .err。
- 同一配对的全断场景，两端都提交了 TCP 并恢复 QUIC，解除故障至首个 UDP 提交分别 7966 和 7927 ms。不能抵消 C 档失败。
- build/weak5 的 bf1 和 cf1 为并发上传单项探测，文件均经 DirectQuic，哈希一致。WPF 和 Avalonia 在约 12 和 24 秒观察到完成，存在差距需复测。
- build/weak6/chart1.log 为 Avalonia 图表 C 档单项探测，故障段成功提交 19 个 UDP 帧、368 个 TCP 帧，恢复段 968 个 UDP 帧。故障段最长冻结 3810 ms，控制 RTT P95 2777 ms，不能据此判定弱网达标。

### 桌面界面语言

启动时读取现有 RelaxDesk 语言设置和系统语言。也可用 `RelaxDesk.Viewer.Desktop.exe --language fr` 仅为这次运行选择语言，支持 en、es、fr、ja、zh-CN 和已加载的语言包，不覆盖其他客户端的语言设置。未知代码返回 2。设备名、主机地址和操作系统提供的内容保持原样。

`python scripts/test-localization.py` 已纳入 Avalonia 项目，核对五种语言的键与占位符。Release 的 `--hwnd-contracts` 以临时设备库构造五种语言的主窗口并检查凭据提示、连接和进度文案。发布包 `--language fr --signin-handoff-contracts` 验证了合成登录、壁纸、错误授权、登录结束和被接管。尚未逐语言人工检查不同 DPI 下的文字截断与屏幕阅读器。

### 独立预览包和隔离升级

保留标准 Host 和 WPF 角色、rdesk 别名和已有安装目录。Windows x64 预览使用独立产品 ID RelaxDesk.Viewer.Desktop，默认目录为当前用户的 Programs/RelaxDesk/ViewerDesktop，开始菜单项为 RelaxDesk Viewer Desktop Preview。仅依赖 Microsoft.NETCore.App 11 x64。包内包含 libjuice、Opus、图形运行库、第三方声明与补丁。MsQuic 使用 .NET 运行时提供的 DLL。预览没有签名，未完成发行验收。

准备 SDK、Release 原生 DLL、libjuice、Opus 和 win-x64 NuGet 还原。按安装指南准备 packaging/relaxpack/SOURCE-REVISION.txt 指定的干净 RelaxPack 源码、Release CLI 和 win-x64 Native AOT 引擎。在已提交且干净的 RelaxDesk 根目录执行以下 PowerShell 7.4 以上命令。BuildId 必须是新目录名。

```powershell
$tools = 'E:/RelaxPack'
dotnet restore src/RelaxDesk.Viewer.Desktop -r win-x64
./scripts/package-desktop-viewer.ps1 -BuildId preview-new -RelaxPackSourceDirectory $tools
./scripts/package-desktop-viewer.ps1 -BuildId isolated-new -RelaxPackSourceDirectory $tools -Isolated
./scripts/test-desktop-install.ps1 -RelaxPackSourceDirectory $tools -PreviousViewerDirectory build/C -WpfViewerDirectory build/B -IsolatedPackageDirectory build/desktop-packages/isolated-new -PreviewPackageDirectory build/desktop-packages/preview-new
```

最后一条的 build/C 应为可信的、与待测程序 DLL 不同的旧版 Avalonia 发布目录，build/B 为已有 WPF 发布目录。脚本将旧版打成测试版本 0.0.1，在 build/desktop-lifecycle-随机编号 下运行，不注册应用、快捷方式或服务。验证占用目标 DLL 时失败类型与旧文件完整性，重新启动旧窗口，正常升级后检查所有文件、窗口、真实 ICE/QUIC 回环，移出一份第三方清单后验证修复，卸载并重新验证 WPF 窗口与目录哈希。文件占用测试仅证明这类升级失败保留旧版。没有模拟断电或所有事务失败。

7cc13cbe 对应 build/desktop-packages/preview-03 与 isolated-01。预览 ZIP 与安装包的 77 个成员按 SHA-256 与发布目录一致。两个安装包的程序与声明一致，包内 desktop-manifest.json 的 JSON 字段顺序可不同。build/desktop-lifecycle-7e9627e7c1034a4680dfa99f60e73e80/result.json 的九个检查通过。此机有现存 Host 服务，不作为干净系统证据。

还需在干净的 Windows 10/11 标准用户环境测试实际预览安装包的运行时检测、默认目录、开始菜单、已安装应用登记、覆盖升级、卸载和 WPF 手动回退。确认既有 WPF 数据与凭据未改，预览用户数据按预期保留，卸载后没有残留入口。保留安装包哈希、系统版本及安装日志。

### 兼容显示与画面缩略图

主页默认 GPU 显示，也可以手动选择软件解码的兼容显示。缩略图默认关闭。选择壁纸时只请求 Host 授权的壁纸。自动画面模式在每次兼容会话首次提交时最多保存一张，手动模式需要在会话内点“将当前画面设为缩略图”。两者只针对已保存或明确选择保存的设备。纯 GPU、登录授权和锁定桌面不取图。切换来源或关闭时移除旧图。两端共用原 WPF 的 BGRA 缩小算法，尺寸上限沿用 WallpaperThumbnailProtocol 的 480 × 270，Avalonia 本地 JPEG 另限 128 KiB。

build/previews 的 B/C 发布成功。C 的 --session-contracts 在合成 Host 验证软件解码自动一次、手动再次取图、暂停时禁止请求、独立的 GPU 会话及拒绝路径。--library-contracts 覆盖像素独立所有权、跨来源延迟写入和撤销。--signin-handoff-contracts 复测了仅登录批准、错误授权、桌面接续与壁纸。早前的 preview-03 安装包不含这批变化。

### 网络变更与系统音频恢复

3437b37f 统一网络变化订阅和媒体收包统计。Avalonia 在模拟网络变化后收到原会话探测回显，初始 UDP 中断后先提交 TCP 再恢复 QUIC。WPF 弱网验证现在也执行正常的心跳停帧检查。此前 build/network-chart-02 使用旧验证路径，B 档第六轮 Avalonia 恢复段没有提交帧且控制回显中断，保留为失败。更新后 build/network-routes2-01 单对 B 档没有触发中断判据，受损段 WPF / Avalonia 为 11.71 / 8.78 FPS，恢复段为 17.64 / 13.52 FPS。单对结果 INCONCLUSIVE，无法排除间歇性停帧。

Avalonia 按 Host 授权协商音频恢复与数据报。控制循环收到有效恢复通知后独立重连，沿用播放时钟与当前音量，撤销或退出后不再启动新播放设备。build/audio1/C 的 --session-contracts 通过。test-audio 合成 Host 切断 TCP 音频，验证原会话的替换播放端收到采样且视频继续提交。该测试和弱网探针使用模拟播放端，未验证物理设备、Opus 数据报或真实音画同步。

### 阶段一对照结论更新

**保留 WPF 默认入口，不授予废弃资格。** 以下结果来自不同构建，不拼接为 Final。未通过的项目继续保留。所有 build 路径均相对仓库根目录。

- build/soak-50f9d89c-01 的连续合成会话运行 7200.012 秒，收帧 212834、提交 212823、Busy 20、位图和读回均为零，退出 resources_empty=true。末次 Viewer 私有内存约 155 MiB，860 个句柄，GDI 22，USER 45。运行 python scripts/analyze_viewer_soak.py build/soak-50f9d89c-01/soak.log 后，11 个窗口中 Host 私有内存中位数由约 239 MiB 增至 390 MiB，后段有回落，growthReview 列出 hostPrivate。仅连续性 PASS，不能据此判断泄漏或通过稳定性验收。期间另有构建和网络测试，需在相同候选独占环境重新采样，检查 Host 分配与回收。
- build/network-chart-02/report.json 使用 build/weak7，共四档各六对，整体 FAIL。B 档第六轮中断。C、outage、files 无功能失败，性能均 INCONCLUSIVE。outage 模拟 UDP 中断，TCP 仍可用。25bba875 起分析器另验 stderr 哈希和中断事件进程号，旧日志缺少这些字段，保留原报告。build/weak8 使用更新后两端重跑 B 档，build/network-interrupt-1 到 -3 三对均无中断或覆盖缺失，build/network-interrupt-summary.json 基线三项 PASS，受损段三项、恢复段帧率、停帧和首次 UDP 时间均 INCONCLUSIVE。单对脚本返回 2 表示待定，三轮外层命令非零。旧故障原因尚未确认。
- 2be519f0 的 build/desktop-packages/preview-04 含系统音频恢复及缩略图，不含其后的弱网测试日志变更。与 isolated-02 配对运行安装验证，build/desktop-lifecycle-5e94600d81494e6397cb88934f31206f 九项通过。隔离目录没有注册真实快捷方式和系统卸载项，干净 Windows 安装与真实设备仍需验证。包未签名。
- 25bba875 两端 win-x64 Release 发布成功。python -m unittest discover -s scripts -p 'test_*viewer*.py' 通过 25 项。尚缺同版本的功能、安全、弱网、稳定性、安装回退和性能全组有效证据。

### 原始控制连接与整段画质复测

8a7c6060 在测试代理约每秒记录一次首个 TCP 连接上下行累计字节、关闭状态与 Host 进程状态。控制可走 QUIC，TCP 空闲不等于控制失活，需同时看应用层回显和提交时确认的控制路径。计数倒退为无效数据，采样间隔超过 2.5 秒时证据不足。测试不更改生产选路。画质按各阶段相对秒对齐，取该秒提交的分辨率、目标 FPS、目标码率组合的排序中位样本，不跨无帧区间填值。报告 lower 为低于 WPF 的可比较秒数，longest 为最长连续秒数。任一降档都留待人工复核，不自动认定为产品退化。文件场景额外保留两端受损期进度与校验完成时间。

build/weak9 两端交替先后顺序，图表 B 档六轮日志在 build/trace-b-1 至 build/trace-b-6，汇总 build/trace-b-6.json。十二次运行均无原始 TCP 关闭、控制回显失活或提交停顿判据触发。恢复段 Avalonia 相对 WPF 目标码率最长连续较低秒数依次为 6、6、42、0、0、0。第三轮结束时两端分别为 4.22 和 5.63 Mbit/s，恢复段实际 14.2 和 17.5 FPS。后三轮反向，WPF 结束档位更低。六轮 WPF 恢复段约 11.1–17.5 FPS，Avalonia 约 13.3–17.1 FPS。基准波动，整体 INCONCLUSIVE。不能据此消除旧 B-6 失败，旧日志没有原始连接采样。Release 两端发布、Smoke 构建及 30 个 Viewer 分析测试通过。

复核命令为 python scripts/compare_viewer_network.py B build/trace-b-1 build/trace-b-2 build/trace-b-3 build/trace-b-4 build/trace-b-5 build/trace-b-6 。

### 文件通道断流与取消

Avalonia 在 Host 协商恢复能力后接受一次同会话文件通道更换。沿用 SessionClient 的绑定校验、队列的源文件身份检查、断点与拥塞限速。显式上传保留已完成的目录项、原作业 ID 及原剪贴板版本，版本冲突拒绝发布。取消时通过新通道请求清除旧检查点。未授权、已撤权、不同会话和临时剪贴板下载均不重放。整会话重连恢复、真实 Shell 复制粘贴和 Relay 路径断流尚未覆盖。

build/files5 的 win-x64 Release 回环验证通过。C 的 --session-contracts 使用 test-clipboard-files 合成 Host，等待夹具主动变更剪贴板，再选取含 2 MiB 随机文件的目录，完成至少 128 KiB 后关闭文件流。观察到从 500000 字节恢复，任务 ID 不变，接收端 SHA-256 一致，原控制、视频实例继续工作。另一会话切断后立即取消，验证没有成品、没有遗留 .partial 且新选择成功。C 的 --file-contracts 覆盖 Unicode、空目录、反复接收、剪贴板冲突、取消和撤权。--session-udp-contracts 复测 QUIC 文件传输。B 的 --file-reattach-contracts 从 524288 字节恢复并通过哈希校验。偏移是实测样本，不是固定要求。

### 普通桌面重连、接管与撤销

build/takeover3 的 B/C win-x64 Release 发布与 --signin-handoff-contracts 通过。C 增加普通授权桌面传输 EOF 后的真实 TLS 重连。回环夹具验证原设备签名、ReconnectOnly、无登录接续令牌、未请求 RDP 抢占、新窗口首帧前无旧输入。第二次连接先关闭视频流，250 ms 后从原控制通道发出 ReplacedByViewer。C 显示被接管，结束连接且监听器无待接入客户端。恢复探测的瞬时异常也沿用 Core 的终止通知等待策略。该分支用任务模拟竞争，未注入真实 QUIC 探测错误。

同一测试以独立 DesktopLibrary 实例分别删除保存的密码和忘记主机。当前会话 EOF 后验证没有新 TLS 连接，已移除的主机和壁纸未重建。Relay 恢复在访客路径发现前后均检查已批准的身份与使用的凭据。C --guest-direct-contracts 通过本机 ICE、QUIC、签名绑定、独立附件和数据报。尚未在真实 Relay 发现过程中撤销信任，也未做双物理 Viewer 抢占。preview-05 基于 fe1e8539，不含本次修复。

### preview-06 中期对照与功能优先级

893b03f8 的 build/abc-final06 使用 build/final06/B 和 build/desktop-packages/preview-06 的 C。三轮同码流 1080p60 回放均 PASS。WPF / Avalonia 的收帧至 GPU 提交 P95 三轮中位数，静态 0.8723 / 0.8808 ms，滚动 0.8828 / 0.8780 ms，动态 0.8922 / 0.8959 ms。软件输入至提交 P95 为 21.1486 / 21.4109 ms，不含物理输入和屏幕发光。六轮固定帧数对照中 B / C 的 CPU 为 353.34 / 277.65 ms/s，私有内存 200.53 / 185.59 MiB，提交延迟 P95 为 1.045 / 1.135 ms，整体 INCONCLUSIVE。弱网 B-3 Avalonia 与 C-5 WPF 均发生 AutoFallbackVideoChannel.ReadStandbyStart 超时，保留 FAIL。100 次生命周期通过。本轮长测在约 64 分钟时按用户要求主动停止，退出阶段的中断记录不计为通过。

后续优先补齐功能，日常资源诊断使用 -Profile Soak -SoakSeconds 300。短测只检查快速增长，不能排除慢速泄漏。Final 已接入隔离安装对照，需同时传入 -RelaxPackSourceDirectory、-PreviousViewerDirectory、-IsolatedPackageDirectory 和 -PreviewPackageDirectory。参测 C 所在目录须和预览安装包逐文件匹配。运行 ./scripts/test-viewer-evidence.ps1 复核基线替换及缺失检查的负例。

build/parity1/C 新增设备更多操作中的重命名、收藏与取消收藏，继续按名称或地址搜索。--library-contracts 验证过期编辑不会覆盖新名称，身份、地址与指纹不变。会话工具栏新增手动刷新，沿用每秒最多一次的规则。--session-contracts 验证刷新后关键帧提交、重复请求抑制、画质不变、隐藏时拒绝。尚未在物理屏幕上验收菜单和焦点。preview-06 不含这组界面修改。


### 阶段 1C · Windows 设备管理与会话窗口

当前按 WPF 功能和界面优先的顺序验收，暂停新一轮性能对照。运行独立的 RelaxDesk.Viewer.Desktop.exe 打开设备管理器。WPF 仍是默认入口。请勿将旧预览安装包当作本次界面变更的验证对象。

- 设备管理器使用 WPF 图标和配色，支持紧凑侧栏、最近连接、收藏、名称或地址搜索、排序、卡片和列表、详情以及定时探测。会话在独立窗口打开。同一设备再次打开时激活已有窗口。
- 添加或编辑窗口按连接、显示、高级分组。未核验的设备仅保存配置，不写入密码或确认 Host 身份。连接文件按 32 KiB 上限读取，导入时要求独立输入 Host 指纹。WPF 与 Avalonia 的设备库、密码和设备密钥仍分开。语言沿用 RelaxDesk 通用偏好，外观保存在独立设备库目录。
- 会话栏提供固定、菜单、最小化、全屏及断开。菜单含缩放、画质、显示器、输入、音频、文件和统计等操作。窗口模式停靠，全屏时切换到独立浮层，可沿顶边拖动、固定或自动收起。窗口测试检查原生视频子窗口存在时的浮层宽度、右上角屏幕坐标、菜单打开和退出全屏后的还原。设置页已接入三级诊断日志。更改信任目标需明确确认，保存时换用新身份并移除旧凭据和密钥。尚未逐项验收编码、系统剪贴板文件和混合 DPI 等行为。

在框架依赖发布目录运行以下命令。会话测试需要本机带合成测试模式的 Host，替换命令中的 Host 路径。窗口测试使用临时设备库，不读取真实设备凭据。

```powershell
dotnet RelaxDesk.Viewer.Desktop.dll --hwnd-contracts
dotnet RelaxDesk.Viewer.Desktop.dll --library-contracts
dotnet RelaxDesk.Viewer.Desktop.dll --signin-handoff-contracts
dotnet RelaxDesk.Viewer.Desktop.dll --session-contracts "E:\RelaxDesk\src\RelaxDesk.Host\bin\Release\net11.0-windows\RelaxDesk.Host.dll"
dotnet RelaxDesk.Viewer.Desktop.dll --session-udp-contracts "E:\RelaxDesk\src\RelaxDesk.Host\bin\Release\net11.0-windows\RelaxDesk.Host.dll"
```

窗口测试覆盖卡片宽度、筛选、收藏、详情、窄窗口、窗口复用、保存与并发编辑保护、连接文件指纹及菜单打开。切屏测试仅让脚本注入的按键进入主窗口回执序列，副窗口通过显式投影坐标测试。真实鼠标和键盘操作、系统文件选择器、不同缩放下的 WPF 逐屏外观对照仍需单独验收。


### 阶段 1C · 对照 WPF 编辑已保存连接

在 Avalonia 的设置页选择「打开 WPF 连接副本」。选择一条记录后先显示草稿，保存时才写入独立设备库。若 Avalonia 已有相同目标则打开已有配置。导入入口使用只读快照，不迁移 WPF 文件，不读 Windows 凭据库，不转移设备身份、历史登录名、目录别名或已核验 Host 指纹。保留 Relay 配置中的路由标识和证书约束，首次连接仍要求核验 Host。不要在外部报告中粘贴设备列表或私有路由信息。

- 连接页按名称、Relay 摘要、可选直连地址、路径与地址族、可展开的高级连接选项和登录凭据排列。已核验的目标可添加相同指纹的目录别名。
- 显示页按 WPF 的体验档位、画面模式、分辨率、回退优先级、帧率与码率等逐项读写。高级页包括码率控制、QP、GOP、QSV、媒体传输、文件限速、乱序重排、预测帧冗余和证书重置。切换档位后修改帧率会转为自定义。文件限速同样作用于重新建立的文件通道。
- 用一条真实 Relay 配置在临时库执行了读取、显示、保存和复读，校验原 WPF 文件字节不变。该配置无主直连地址，自定义 60 FPS、8 Mbit/s，启动全屏，禁用自适应重排和预测帧冗余。两端渲染的三页样图替换了设备名和服务器标识。检查过数值控件实际尺寸与选中值。字体、焦点样式和滚动条尚有差异。
- 复测命令为 `dotnet RelaxDesk.Viewer.Desktop.dll --saved-editor-contracts`，需要当前用户已有 WPF 配置。常规 `--hwnd-contracts` 使用合成数据。真实 Relay 和物理主机未自动登录。合成 Host 不提供 HEVC 和 AV1，能力协商与选项持久化不能作为真实硬件码流验收。4:4:4、混合文字增强、HDR、物理键盘和多 DPI 仍需分项复核。

### Windows Relay 管理与连接编辑回归

- 设置页管理服务器，连接编辑器选择服务器并按设备 ID 查询。两个 Windows 客户端共用服务器目录合并、代理和证书更新、在用删除保护逻辑。连接尝试前和设备发现后检查已保存的目录设置是否变化。
- Avalonia 发布目录运行 `RelaxDesk.Viewer.Desktop.exe --saved-editor-contracts`。本机 1 条 WPF 记录在隔离库中回填、保存并重新读取，原文件逐字节一致。该记录只有 Relay 路由，直连 IP 用合成记录验证。未读取已保存密码或连接真实主机。
- 该命令包含 `--hwnd-contracts` 的窗口检查。一次性证书和密钥的本地 HTTPS 测试通过，覆盖拒绝证书、拒绝服务器身份、确认后保存代理选项、切换目录清空邀请码、签名激活和查询设备。WPF 的 `--relay-server-ui-contracts` 也已通过。
- 待验证实际代理、证书轮换、浏览器管理员审批和外部 Relay 联机。选择器控件与焦点样式仍需逐项对照 WPF。

### 剪贴板文件上限

设置页提供与 WPF 相同的 128、256、512 和 1024 项选择，并保留自定义值。选择后写入独立设备库并更新已有连接，新建和导入连接继承已选值。已建立的会话在下次连接时使用新上限。共用传输队列对剪贴板操作接受指定的上限，普通文件管理器仍限制为 128 项。

窗口测试已验证选择 512 后已有和新增记录的持久化。运行 `dotnet RelaxDesk.Viewer.Desktop.dll --file-contracts` 在临时目录和本地管道验证自定义 129 项上限，129 个文件完整收发，130 个在发布前拒绝。已通过取消、撤权、重复接收和剪贴板版本冲突测试。此测试使用模拟发布器，未验证跨机系统剪贴板和最高 1024 项批量传输。

### 设置界面和会话日志

设置卡片沿用 WPF 的控件顺序、540 最大宽度、20 内边距和分隔线，额外保留打开 WPF 连接副本入口。独立配置位于 `%LOCALAPPDATA%/RelaxDesk.Viewer.Desktop`，日志位于该目录下的 `logs/viewer.log`。默认关闭，标准记录关联编号、会话事件、异常类型和 HRESULT，详细级别在每次尝试结束时增加收帧、提交、位图和 GPU 忙计数。使用 Windows 共用的有界队列及滚动日志。未覆盖 WPF 全部逐帧音视频和光标诊断。

- `--saved-editor-contracts` 通过设置导航、宽窄布局、切换日志级别和异常消息排除测试，并复核真实 WPF 连接源文件不变。
- `--signin-handoff-contracts` 使用临时库及本地 TLS 会话，验证日志包含连接、重试、帧计数和结束事件，并排除测试用户名、密码、地址和证书指纹。未连接实际用户主机。

### 编辑器保存和凭据回归

“保存”和“保存并连接”共用名称、地址、账号和路由校验。编辑时默认按钮为保存，取消按钮支持 Esc。更改地址或账号清空输入的密码，更改目标取消尚未保存的信任重置。已验证的 Avalonia 连接用占位提示表示已有凭据，编辑器不将密码读入输入框。取消保存密码或切换账号后保存会删除旧凭据。首次认证前仅在当前设备库实例内暂存用户明确勾选的密码，退出后不保留。与 WPF 的差异是首次认证前不写入 Windows 凭据管理器。

- `--saved-editor-contracts` 通过真实记录隔离回填及保存。另以合成数据验证空名称、缺地址、端口越界、无用户名、短密码、附加地址错误、指定地址格式错误及 IPv4/IPv6 限制冲突，逐项检查提示、连接页焦点和记录数量。
- `--library-contracts` 使用临时 Windows 凭据验证重命名保留密码、切换账号清除、取消勾选清除和旧窗口写入保护。未使用真实 WPF 密码。

### 首次登录与内存凭据

- 新建连接勾选保存密码，保存后清空密码框。在本次运行中重新打开时可继续使用。取消勾选并保存、换账号、重置目标或删除连接均清除暂存项。编辑器显示五语言提示。
- `--saved-editor-contracts` 验证重新选择、取消保存、切换账号、更新目标、删除和独立库隔离。真实 WPF 配置只作无凭据回填验证。
- `--signin-handoff-contracts` 使用合成 TLS 主机和随机密码。拒绝真实弹窗中的指纹后，服务端收到零字节登录数据，客户端未保存指纹和凭据编号。再次连接核对完整指纹后，认证成功才写入 Windows 凭据管理器。重连、撤销和日志隐私测试通过。没有连接外部主机。

### 画面模式与预设一致性

两个 Windows 编辑器共用画面模式解析和控件显隐规则。自动模式选择高色度优先时显示色度后端，RGB 无损和两种 4:4:4 模式隐藏普通编码器选项。重新选择预设清除旧 HEVC 4:4:4，文字清晰按 WPF 测试约定使用 H.264 4:4:4，避免与混合文字增强同时启用。旧配置的冲突标志继续按 WPF 的显示优先级解析。

- WPF 原有自动画质测试第 7 项先复现文字清晰冲突。修复后，按 54a39c5f 的现行默认值同步运动模式自动码控和低带宽 120 秒 GOP 测试预期。重新运行 --automatic-quality-contracts 通过 64 项检查，--device-manager-contracts 使用本机模拟 Host 通过。
- Avalonia --saved-editor-contracts 通过 8 种画面模式与全部自动编码优先级的字段显隐、从 HEVC 4:4:4 切换到 5 个预设及重新加载测试。本机 WPF 记录在隔离库往返，源文件逐字节不变。上述结果仅验证配置和 UI，不代表实际硬件编解码性能。

### 显示器选择、记忆和恢复

两个 Windows 客户端共用物理显示器标识和授权列表匹配规则。Avalonia 菜单显示分辨率、缩放、主屏标记和选中状态，混合布局在全部屏幕项提供提示。只有经过验证的设备在目标画面呈现后才更新偏好。重连后首次可用画面触发一次恢复，找不到唯一且获授权的目标时保留当前画面。拒绝旧显示拓扑中的切换请求。

- WPF --display-session-contracts 使用本机合成 Host 验证切屏、独立窗口和输入坐标。
- Avalonia --library-contracts 验证跨库读取、编号变化、无权限、不可用、重复标识、全部屏幕及过期写入保护。
- Avalonia --session-contracts 和 --session-udp-contracts 均已通过。合成 Host 上从全部屏幕切换到单屏，再返回全部屏幕，按已呈现的身份恢复单屏并验证新一代输入。此处在同一连接内重新建立选择状态，未完成物理多屏热插拔、跨机重连和混合 DPI 人工验收。

### 主机分辨率和独立显示器窗口

Avalonia 会话菜单根据主机已发布的显示器和可用模式显示临时分辨率与恢复原始分辨率选项。打开独立显示器窗口时禁用修改，再次点击独立窗口开关可关闭这些窗口。确认框默认取消，确认后再次检查会话、输入权限、显示代次与可选模式。发送前释放按键，等待拓扑变化或对应失败回复期间拒绝重复提交和切屏。失败通过对话框提示。

- --saved-editor-contracts 通过默认取消、明确接受、断开取消和失败提示的窗口检查，WPF 原配置不变。
- --session-contracts 使用 test-displays 的 host-resolution 合成接口，在 TCP/TLS 会话验证 640 × 360 → 512 × 320 → 640 × 360、过期代次、未提供的模式、重复请求及恢复后的输入回执。没有修改真实显示设置。
- 尚需在获准的实体主机上检查窗口移动、显示驱动拒绝、拔插和断开时自动还原。此处未验证真实主机失败回复到弹窗的完整链路。

### 画面缩放和平移

Avalonia 会话菜单提供适应窗口、50%、75%、物理像素 100%、125%、150%、200%、300%、400% 和 25–400% 自定义比例。超出视口时显示水平和垂直滚动条，按物理像素计算裁剪。修改缩放同步当前设备偏好，重连沿用本次选择，切屏后重置平移。重新绘制前沿用原有输入保护。

- WPF --viewport-contracts 通过 32 项检查。Avalonia --saved-editor-contracts 验证缩放选项、边界、合成 4K 图像右下角映射、适应窗口和真实记录无损回填。
- --signin-handoff-contracts 验证 137% 自定义缩放保存和登录桌面接续。--session-contracts 和 --session-udp-contracts 用合成 Host 验证 400% 缩放、平移到右下角和恢复适应窗口后原生子窗口的输入映射。尚未人工验证跨不同 DPI 显示器拖动、实际鼠标滚动条操作和物理屏幕像素。

### 快捷键菜单与锁屏会话

Avalonia 沿用 WPF 的 15 项快捷键顺序和翻译。打开菜单时释放已按下的远端按键，输入不可用时禁用快捷键与文本发送。主窗口与独立屏幕窗口分别跟踪本地按键，重复和松开沿用按下时的路由。只有明确协商锁屏安全注意序列且画面允许输入时才显示 Ctrl+Alt+Del，发送时重新检查。主机授权逻辑不变。首帧尺寸通知在平移为零时只刷新滚动条，避免重复重绘短暂阻塞已就绪的输入。

- Avalonia --saved-editor-contracts 通过菜单顺序、按键配对、视口及 WPF 真实记录回填检查。--signin-handoff-contracts 验证普通会话拒绝安全注意序列、模拟锁屏授权后按钮可见且回环端收到当前显示代次请求、登录接续及撤销。
- WPF --input-ui-contracts 通过 113 项非注入式检查，--signin-handoff-contracts 通过本地 TLS 登录接续。
- 未触发实际 Windows 安全注意序列，未验证物理键盘、真实锁屏桌面、系统保留组合键拦截或输入法上屏。

## 阶段一 · 远程文本窗口与写入回执

- `--saved-editor-contracts` 复测本机一条 WPF 连接副本，原文件逐字节不变。文本窗口验证预编辑隔离、已提交多行文本、重复点击、乱序回执及旧主机兼容。
- `--session-contracts` 和 `--session-udp-contracts` 均验证三种输入模式与请求序号。模拟主机返回结果未知，不能据此判断目标应用已经收到文字。TCP 另验证双端内存剪贴板写入成功，未访问系统剪贴板。
- 手测仍需在获准的 Windows 主机上切换输入法，检查候选词未提交时无法发送、提交后仅上屏一次，以及剪贴板授权和撤销后的实际行为。

## 阶段一 · 编辑连接的最近直连地址

“高级路由”沿用 WPF 的最近直连地址提示。打开记录时按设备 ID 和已验证的主机指纹查询进程内缓存，提示只读，待重置信任时隐藏。`--saved-editor-contracts` 使用模拟 IPv6 查询结果验证显示和清除，检查主地址与附加地址不变，并确认本机一条 WPF 连接副本未携带提示。未用真实主机填充缓存。

## 阶段一 · 管理器编辑对话框

新建、编辑及打开连接副本使用管理器居中的模态窗口，不单列任务栏按钮。保存并连接通过表单检查后，同一窗口解除所有者关系并独立显示。附加地址显示两至四行，超出后滚动。

`--saved-editor-contracts` 在临时设备库触发已有连接的取消、重开与保存按钮，核对持久化结果。用 Windows IsWindowEnabled 检查管理器在编辑期间禁用、取消、保存和切换至独立窗口后恢复。十行地址与四行等高且未截断。独立窗口切换直接调用切换方法，未从真实连接执行登录，也未验证跨 DPI 居中。

## 阶段一 · 编辑后保存并连接

`--signin-handoff-contracts` 在临时设备库重开待验证的连接、改名并触发“保存并连接”按钮。核对已保存的设备 ID、地址、用户名、会话标题和管理器可用状态。经本机 TLS 模拟主机确认完整指纹，完成登录桌面到用户桌面的接续，检查凭据入库、接管终止后返回表单的名称和凭据撤销。仅此测试的管理器关闭定时在线探测，以免额外请求进入脚本化登录监听器。未连接用户保存的真实主机。

## 阶段一 · 设备管理器退出

普通关闭管理器时停止新建窗口，取消在线探测，等待子窗口关闭和刷新任务退出后再关闭管理器。系统关机和应用强制退出不延迟关闭。

`--saved-editor-contracts` 在临时库中启动两个回环登录，并触发一次手动刷新。监听端读到四条 TLS 握手后不应答，连续关闭管理器两次，验证退出期间不能再新建连接，管理器关闭事件发生时子窗口和登录状态均已释放，四条连接均收到 EOF 或连接重置。该测试关闭定时刷新，未覆盖系统关机或多台实体主机同时播放视频时退出。`--signin-handoff-contracts` 回归通过。

## 阶段一 · 已保存设备的连接失败页

管理器发起的连接失败后，保留名称、目标、状态、可选预览背景和重试、编辑、关闭操作。管理器标记连接失败。重新操作时按 ID 从库中读取最新记录，已删除时只关闭旧窗口。收到会话接管通知不进入失败页。

`--saved-editor-contracts` 使用临时设备和回环 TLS 握手中断，验证失败页、设备状态、改名后重试、编辑、关闭和删除后禁止重连。`--signin-handoff-contracts` 验证正常接管未显示失败页。未验证实体主机错误、背景模糊效果或跨 DPI 截图一致性。

## 阶段一 · 管理器连接等待页

设备登录与保存并连接共用等待页，显示设备、端点、状态、环形动画、进度条及取消按钮，沿用设备预览开关。初次授权成功后切换到会话工具栏、视频子窗口及保存的全屏模式。失败页复用卡片布局。

- `--saved-editor-contracts` 使用本机等待中的 TLS 握手检查启动全屏选项未提前生效、视频句柄为零、无远程工具栏、状态和进度可见，取消后会话退出且动画停止。使用临时 JPEG 验证等待页与失败页各自加载、释放背景。
- `--signin-handoff-contracts` 从保存并连接进入本机 TLS 登录，在首个可输入画面检查视频句柄、会话工具栏与等待进度消失。未做实体显示器跨 DPI 截图比对。

## 阶段一 · 断线重连与显示器分窗

普通桌面连接中断时尝试从解码线程退出前保留的已提交画面生成内存静帧。快照不可用时只显示重连提示。登录桌面接续不显示静帧。提示层提供取消，工具栏和远程输入等新画面就绪后才恢复。分窗布局仅保留在本次连接内，按显示器 ID 恢复仍可用的分窗。

- `--signin-handoff-contracts` 用本机 TLS 和软件画面验证登录接续不带静帧、普通桌面重连带静帧、工具栏禁用、画面更新与恢复输入。测试等待界面处理画面就绪通知，终止时等待按钮处理程序恢复表单。最终连续两次通过。
- `--reconnect-gpu-contracts` 使用硬件 H.264 和 D3D11 呈现合成画面并读取中心像素，验证全屏提示层、重复进入不替换静帧、替换渲染器可提交、取消和资源释放。未进行硬件解码下的真实网络断线测试。
- `--session-contracts` 和 `--session-udp-contracts` 验证共享画布的分窗销毁和按标识恢复，移除的窗口不重新打开。TCP 复测增加位置断言。分窗测试在同一会话内重建，尚未验证多台实体显示器跨网络重连、拔插及混合 DPI。

## 阶段一 · 连接统计窗口

从会话工具栏“统计”打开独立窗口。概览每秒采样，保留 40 个趋势点，路径切换区间不显示混合速率。网络页显示视频和控制路径、恢复能力和选路事件。详情含地址和活动 ID，性能页显示提交、队列、丢弃、音视频与阶段耗时。Ctrl+C 复制完整详情。分享报告省略地址、活动 ID、主机扩展原文和选路时间线。诊断 ZIP 复用 WPF 导出器，仅包含结构化样本、系统信息、编解码能力和本次连接获准导出的事件名称及 HRESULT。

- `--signin-handoff-contracts` 在本机 TLS 会话核对重复打开、四页切换、窄窗口、连续采样和会话结束清理。导出临时 ZIP，解析四份 JSON，验证关联事件，并检查包和分享文本不含测试地址、密码、指纹或活动 ID。
- `--session-contracts` 验证音频统计以及关闭窗口后音频链路恢复。`--session-udp-contracts` 验证 UDP 网络样本。原 WPF `--statistics-contracts` 本地合成 Host 回归通过。
- 未触碰系统剪贴板，未手测文件选择器。窄窗口下用合成路径检查直连合并、全中继、P2P 视频与中继控制、直连双通道的拓扑线数及中继节点。编码器细节、跨 DPI 布局仍待对齐。以上为功能检查，未进行性能对比。

## 阶段一 · 编码器详情和视频尺寸

两个 Viewer 共用 Windows 层的 PresentedVideoPath。每次连接单独保留最近八条编码状态，只匹配不晚于已提交帧且代次、基础编解码器、硬件标记和尺寸一致的最新状态。统计详情和工具栏提示使用本地化描述，包含实际编码方式、解码和显示路径、码率控制、GOP、QP 及回退原因。主机没有上报时不推测编码设置。采集、传输和本地视频窗口尺寸分开显示。仅本地详情和完整复制内容包含主机提供的编码器名。

- Avalonia `--session-contracts` 和 `--session-udp-contracts` 在合成 Host 上验证实际收到的编码器状态、采集尺寸、显示尺寸和提交代次。
- `--signin-handoff-contracts` 在画面就绪后补发状态，核对完整详情、分享文本和 ZIP。ZIP 含结构化帧率限制，不含测试编码器名称。两个 Viewer 均通过登录接续。
- WPF `--toolbar-contracts` 和 `--statistics-contracts` 通过。尚未在多种物理显卡上逐项核对 QP、GOP 调整和硬件回退。

### 阶段一 · 工具栏实时统计

从会话菜单打开统计叠层，工具栏从 40 增至 82 DIP。每秒显示帧率、应用码率、传输、丢包、RTT、已提交画面的编码信息和音视频延迟。传输版本切换后重新采样，断开时停止计时并清空提示。

Release win-x64 发布、登录与重连契约、已保存连接编辑契约和五语言审计通过。登录契约检查展开、速率更新和断开清理。编辑契约用一条 WPF Relay 记录的隔离副本，原库字节未变。未连接真实主机，尚未人工比对混合 DPI 全屏下的文字截断与悬浮定位。

### 阶段一 · 编辑已保存的 Relay 连接

重新选择相同的 Relay 目标保留输入中的密码，切换设备、清除 Relay 或修改 IP 会清空。仅有 Relay 的条目载入时恢复默认端口 48200。Release win-x64 发布和五语言检查通过。--saved-editor-contracts 使用一条隔离的真实 WPF 记录及临时密码验证上述操作，IP 编辑使用文档示例地址，未连接真实设备。原库字节未变。

### 阶段一 · 连接编辑窗口工作区适配

以管理器所在屏幕的工作区和缩放计算初始客户区，沿用 16 × 39 DIP 的窗口边框与标题栏预留值，客户区限制在 490 × 390 至 608 × 641 DIP。Relay 操作和底部按钮空间不足时换行。Release win-x64、五语言审计和 --saved-editor-contracts 通过。最小窗口下验证加宽的连接按钮换行，以及真实 WPF 副本中 Relay 卡片、主机、端口及路径控件的水平边界，原库字节未变。150% 缩放使用工作区数值测试，尚未在混合 DPI 实机上逐像素核对。

### 阶段一 · 为受保护目录准备文件

启用剪贴板同步且会话允许文件剪贴板时，可在文件传输菜单选择“为受保护目录准备文件”。按当前远端文件清单下载到本地应用数据 RelaxDesk/Clipboard 下的独立目录，校验完成任务和顶层路径后按剪贴板版本发布。临时文件保留供后续粘贴，普通选择目录接收不改剪贴板。用户通过资源管理器自行粘贴并按系统提示授权。

Release win-x64 发布、--file-contracts、--session-contracts 和五语言审计通过。命名管道传输使用实际文件树，模拟本机剪贴板验证顶层选择和版本冲突。尚未手动验证 Windows 资源管理器与 UAC 粘贴，未实现 WPF 的虚拟文件按需拉取。

### 阶段一 · 双向虚拟文件按需拉取

连接编辑器的凭据区域中，先打开本次剪贴板同步，再单独勾选文件同步并保存连接后立即连接。文件开关默认关闭，不写入设备记录。协商成功后复用 Windows 虚拟文件提供程序和仅可读取本次复制选区的反向通道，剪贴板任务结束时关闭反向通道。准备受保护目录文件时按当前虚拟选区和版本校验，避免误用最新的其他清单。

Release win-x64、--file-contracts、--saved-editor-contracts、--session-contracts 和五语言审计通过。命名管道验证列举不下载、按需读取字节一致、权限撤销、剪贴板任务关闭及清单释放。合成 Host 不签发反向文件票据，TCP/TLS 回归仅证明兼容性。两台真实 Windows 仍需分别复制文件夹并在另一端资源管理器粘贴，验证进度与取消、断线及受保护目录提示。当前尚缺 WPF 的粘贴进度窗口。

### 阶段一 · 双向剪贴板粘贴进度

虚拟文件发送和接收均接入会话所属的非激活进度窗口，显示文件名、百分比、速度、预计剩余时间和校验结果。传输中可以取消，终态自动关闭，断线停止定时器。Release win-x64 发布、--file-contracts、--saved-editor-contracts 和五语言检查通过。命名管道验证两端回调完成及字节数，窗口测试使用模拟进度验证不抢激活、取消请求、校验、零字节完成和断线清理。真实双机资源管理器粘贴中点按取消及混合 DPI 拖动仍需实测。

### 阶段一 · 剪贴板文件数量超限提示

Windows 剪贴板报告文件数量超过上限时，在会话顶部显示可拖动的非激活窗口。沿用 WPF 的两套文案，区分可调整的配置与最大上限。新提示替换旧提示，可手动关闭，五秒自动关闭，断开会话时清理。

Release win-x64、--saved-editor-contracts、--file-contracts 和五语言检查通过。窗口测试直接传入超限数量，验证两种提示、替换、不抢焦点与定时器清理。文件测试独立验证 129 项通过和 130 项超限。未操作真实系统剪贴板，双机触发及混合 DPI 位置仍需实测。

### 阶段一 · 剪贴板独立恢复与图片按需传输

开启本次剪贴板同步后协商通道恢复与延迟图片，控制循环校验恢复票据，仅保留最新通知，复用 SessionClient 的认证重连和 ClipboardContentSession 的重试期限。回环 test-displays 场景复用测试显示器附件路由器，正式 Host 仍使用原附件路由器。

Release Host 与 Viewer 构建通过。--session-contracts 在 TCP/TLS 会话中关闭原剪贴板发送方向，验证重新绑定、新文本写入确认和同会话画面继续更新。--session-udp-contracts 验证 UDP 会话兼容性，未模拟 UDP 下剪贴板中断。dotnet run --project src/RelaxDesk.Tests -c Release --no-restore -- --clipboard-content 通过 149 项检查，包含内存提供程序的按需图片与恢复。五语言审计通过。未验证真实双机系统剪贴板。

### 阶段一 · 会话视频设置菜单

工具栏按 WPF 顺序提供帧率、码率、视频分辨率、自动画质与体验预设。根据当前已呈现编码、主机缩放能力和设置确认状态控制选项，提示主机限制和重连要求。跟随窗口使用原生客户区像素和画面宽高比，窗口变化后等待 400 ms，受设备指定高度限制，不保存临时窗口尺寸。手选固定分辨率退出跟随模式。

Release win-x64 发布、五语言检查通过。TLS 登录与重连契约触发帧率菜单并核对设备保存值与缩放。--session-udp-contracts 验证手动及自动画质、低带宽 720p、按宽高比选择上限、请求 1080p 后自动偏好不变。尚未在混合 DPI 多屏环境下逐项点击和拖动比对。

### 阶段一 · 会话声音和麦克风

声音菜单采用 WPF 的独立静音和 0、25、50、75、100% 档位，通道恢复时保留静音状态。麦克风支持相同档位，设备、增益及静音写入对应设备偏好，恢复偏好不会自动打开采集。菜单打开时显示活动采集电平与恢复状态。

Release win-x64、--saved-editor-contracts、--session-contracts、登录重连契约和五语言审计通过。合成音频通道中断后，替换的测试输出端静音期间无写入，取消静音后重新收到音频。临时设备库核对麦克风偏好与重连后未采集。未使用真实音频设备，电平显示与远端听感待实测。

### 阶段一 · 无损与智能文字精修显示路径

按 WPF 的协商结果选择首帧呈现路径，纯 Deflate、4:4:4 和已协商的智能文字精修使用位图呈现。H.264 4:4:4 按本机能力协商六线程，解码器使用协商结果。请求智能文字精修但未协商成功时在已呈现画面诊断中提示回退。

Release win-x64、五语言和 TCP/TLS --session-contracts 通过。回环合成 Host 实测纯无损呈现 DeflateBgraDelta，精修请求呈现普通 H264 且诊断正确。VideoHostSession.Handshake.cs 仅在纯 deflate 列表加入 LosslessRgbTiles，后续精修要求同时存在 h264 与该标记，当前条件互斥。此次未改变共享 Host 或 WPF 默认协商。精修成功路径仅检查模拟能力列表的呈现选择，未验证真实精修帧或物理 4:4:4 编解码。

### 阶段一 · 设备菜单与会话中编辑

管理器支持 Ctrl+F 选中搜索内容、Esc 先清搜索再关详情、F5 刷新及 Shift+F10 或菜单键打开设备菜单。设备菜单按 WPF 顺序排列，按会话状态显示取消连接或断开连接，保留单独删除凭据入口。已有连接时编辑窗口单独归属管理器，取消编辑保持原会话，保存并连接复用已有会话。

Release win-x64、--saved-editor-contracts、五语言审计通过。真实 WPF 条目只在隔离库回填，源文件字节不变。快捷键测试覆盖 Ctrl+F、Esc 和 Shift+F10。回环 TLS 等待期间从设备菜单打开编辑，核对地址端口、临时密码隔离、取消、保存并连接未另建连接与管理器取消清理。真实双机会话与实体菜单键未人工验证。

### 阶段一 · 设备卡片与详情

按 WPF 区分卡片简短状态和列表、详情中的完整状态，仅在线时显示 RTT，已连接设备跳过重复可达性探测。卡片增加状态点、收藏图标、完整地址提示和辅助功能名称。详情按设备 ID 从设备库读取，筛选后保留，设置页及窄窗口隐藏。刷新状态复用原按钮，保持键盘焦点。

Release win-x64、--saved-editor-contracts 与五语言审计通过。测试覆盖卡片辅助功能属性、状态更新保留编辑按钮焦点、零条匹配时保留详情和设置页隐藏。真实 WPF 副本编辑回归原库字节未变。未进行实体屏幕逐像素比对或屏幕阅读器实测。

### 编辑连接三页视觉复核

在 Windows 桌面运行 `RelaxDesk.Viewer.Desktop.exe --language zh-CN --editor-snapshots <新目录>`，导出 editor-0.png 至 editor-2.png。仅渲染临时库中的示例窗口内容，不读取真实设备用于截图。此次按 608×641 对照 WPF，调整标题、字段、选中标签、Relay 卡片、输入框及底栏。焦点边框、滚动条、禁用配色和字体光栅化仍有差异，未覆盖多 DPI。

Release win-x64 框架依赖发布、`--saved-editor-contracts` 和 `--signin-handoff-contracts` 通过。真实 WPF 库 1 条 Relay 配置只在临时库往返，源文件字节未变。直连地址使用测试数据，登录使用回环测试端。未连接真实设备。

后续复核已调整禁用的组合框、按钮和组合框焦点下划线。切页后定位到首个选项，保留标签头的键盘导航焦点。重新发布并运行 `--saved-editor-contracts`，检查活动窗口中显示页和高级页首项焦点及校验失败后的错误定位，通过。重新渲染三页，未验证不同系统主题下的视觉一致性。

编辑器滚动条改为内容溢出时占用 10 DIP，取消按标签序号预留宽度。Release win-x64 框架依赖发布及 `--saved-editor-contracts` 通过。最小窗口下验证高级页可滚至末项且底栏不遮挡，恢复尺寸及切页后检查留白与滚动偏移。608×641 连接页截图中字段右缘与 WPF 一致，Fluent 滚动条仍带箭头，滑块外形与 WPF 不同。未实测跨 DPI 切屏。

编辑器保存后按实际保存的 Relay 记录刷新名称和代理选择。重置身份或删除连接成功后清除旧 ID 的最近直连缓存。Release win-x64 框架依赖发布、`--saved-editor-contracts`、`--library-contracts` 通过。1 条 WPF Relay 配置在隔离副本上模拟编辑期间更新服务器并保存，源库字节不变。测试以回调核对缓存清理的 ID 和次数，覆盖过期写入冲突，未对真实主机执行重连。随机凭据和 CNG 测试覆盖轮换及删除。

### 全屏会话工具栏复核

对齐 WPF 的分隔线、居中设备名、状态点和可拖动区域。统计 HUD 开启时取消固定仍保持展开，关闭后恢复自动收起。全屏切换同步更新图标、提示和自动化名称。Release win-x64 框架依赖发布、`--saved-editor-contracts` 与 `--signin-handoff-contracts` 通过，覆盖原生窗口上方的浮层定位、全屏往返、自动收起计时器、统计采样及模拟登录切换。未验证实际读屏播报和跨屏拖动。窗口模式仍有独立工具栏，会话菜单分组尚未完全对齐。

### 窗口模式会话入口

窗口模式下右键标题栏，从 Windows 系统菜单选择会话操作，或在远程画面持有键盘焦点时按 `Ctrl+Alt+Home` 直接打开会话菜单。菜单提供进入全屏与断开操作。正常连接时收起常驻工具栏和普通连接状态文字，保留异常通知。启用统计 HUD 或系统菜单注册失败时保留窗口工具栏。全屏仍使用顶部浮层。

Release win-x64 框架依赖发布、`--saved-editor-contracts` 和 `--signin-handoff-contracts` 通过。测试向本进程窗口发送系统菜单命令，检查窗口占位、异常提示、全屏菜单回调、退出清理及模拟登录重连。未用实体键盘或鼠标验收，菜单分组仍待对齐。

### 会话菜单分组

按 WPF 顺序分为输入与文件、显示与画质、音频、统计四组。显示器与缩放改为侧向子菜单，受保护文件夹复制放在发送文本后，保留独立文件传输入口。关闭父菜单同步关闭子菜单。Release win-x64 框架依赖发布、`--saved-editor-contracts`、`--file-contracts` 通过，包括无文件权限时隐藏、缩放输入框显示与父菜单关闭、临时目录受保护文件暂存及撤销。尚未实测多显示器点击和高 DPI 菜单位置。麦克风设备和增益仍在主菜单内。

### 麦克风会话子菜单

主菜单显示当前麦克风状态，子菜单按 WPF 顺序提供开关、采集时的电平、设备选择、静音和五档增益。仅允许状态查询时保留刷新或取消，断开后禁用。Release win-x64 框架依赖发布、`--saved-editor-contracts` 和 `--signin-handoff-contracts` 通过。模拟权限验证静音与增益独立、撤权及失效控件点击、仅查询和断开状态。回环登录重连验证设备、静音和增益恢复。未采集音频，物理设备热插拔与实际电平显示待验证。

### 逐屏窗口布局

共享画布的附属窗口采用 WPF 本地化标题、非激活显示、36 DIP 级联偏移。按 640×480 外框估算 624×441 客户区，工作区不足时缩小尺寸及偏移。已保存的窗口位置优先，原屏幕消失时重新排列。

Release win-x64 框架依赖发布、五语言检查、`--session-contracts` 和 `--session-udp-contracts` 通过。回环三屏共享画布验证负坐标映射、窗口释放及按显示器 ID 恢复。TCP/TLS 全通道 DirectTcp，UDP 测试视频和文件 DirectQuic、控制 DirectTcp。150% 和 200% 使用合成工作区计算，尚未实测物理屏幕切换、系统边框差异。共享裁剪不覆盖 WPF 的逐屏独立视频流。

### 超大拓扑独立视频通道

Windows 直连且无合并画布、授权屏幕至少两块、合并尺寸超限时，逐屏窗口按 WPF 上限取两路。复用 SessionClient.AttachDisplayVideo 的证书校验和票据绑定，每路独立接收 H.264、硬解码和 D3D11 提交。首帧后才开放带显示器 ID 的输入，按布局代次、画质代次与窗口存活状态检查。关闭先取消、等待工作线程退出再销毁窗口。

Release win-x64 框架依赖发布和五语言检查通过。`--session-contracts` 在回环 test-displays 的 4k 模拟双屏下验证两路实际 GPU 提交、分别收到两个目标 ID 对应的 Host 输入回执、关闭后旧回调拒绝输入和窗口释放。`--session-udp-contracts` 通过共享三屏回归，独立附加流仅验证直连 TCP/TLS。未覆盖实体双屏、独立流软件回退、首帧超时恢复、画质变更重绑及流中断恢复。此处没有性能比较。

### 独立流恢复与画质重绑

Release win-x64 框架依赖发布及 `--session-contracts` 通过。TCP/TLS 回环双 4K 使用 `4k-recovery` 主动断开左屏附加流，验证另一屏绑定保持、旧输入失效及新绑定逐屏输入回执。`4k-first-frame-stall` 验证首帧超时后只重试一次，两屏都能提交 GPU 帧。每路连续稳定显示五秒后可再次恢复。画质切换等待主画面就绪后按屏幕 ID 重新计算尺寸，双路 720p 重绑不消耗故障重试次数。测试开启初始画质、指针同步及缩放协商。尚未验证连续故障、实体双屏或独立流软件解码。

### 独立视频流位图回退

独立窗口按设备偏好支持直接软件解码。GPU 路径出现图形兼容错误时，单独为该屏重新申请附加流，先尝试硬件解码到位图，再回退到软件解码。每路复用一个 BGRA 缓冲区，沿用主窗口 BitmapOutput 的原生显示逻辑。解码无输出时跳过提交，显式重绘可复用上一帧。

Release win-x64 框架依赖发布和 TCP/TLS `--session-contracts` 通过。双 4K 合成 Host 覆盖双路强制软件解码，以及注入 GPU 路径异常后一路使用硬件位图、另一路注入硬解异常后使用软件位图。验证两路首帧提交、Host 逐屏输入回执、关闭后旧输入失效和释放。故障注入发生在解码前，未实测物理 GPU 移除或驱动重启。

### 最小化与视频暂停

协商 video-pause-v1 后，主窗口最小化且没有可见共享裁剪窗口时请求暂停主画面，恢复时等待新帧再放行输入。已提交首帧的独立窗口按显示器 ID 和布局代次分别请求暂停与恢复。未协商时沿用本地显示门控。

Release win-x64 框架依赖发布、五语言检查、`--session-contracts` 与 `--session-udp-contracts` 通过。TCP/TLS 与 DirectQuic 视频均收到主画面暂停及恢复回执，TCP/TLS 双 4K 用例还核对独立屏回执。分辨率测试初次未取得 Windows 前台，原生层拒绝按键。测试现先恢复前台窗口，保留原有输入保护。仅验证控制回执、隐藏时输入与提交门控及恢复，未测实际节省的流量和物理多屏行为。

### 逐屏窗口输入和共享暂停范围

隐藏、最小化或退出的附属窗口不再接收输入。独立窗口的临时指针修饰键使用对应的显示器 ID，与鼠标和键盘使用相同的通道检查。Release win-x64 发布、TCP/TLS 和 UDP 回环测试通过。独立双 4K 场景在一块屏最小化时拒绝该屏输入，另一屏模拟右 Ctrl 同步及清理，收到两个目标 ID 正确的 Host 回执。共享三屏场景验证主窗口最小化后仍有正常状态的附属窗口时不提前暂停，最后一块最小化后暂停，恢复任一块后恢复。回执验证协议行为，实体键鼠和多屏前台切换尚待实测。

### 自动降低分辨率与大帧丢失保护

连接编辑器的“允许自动降低分辨率”现在传给直连自动画质策略，切换会话画质时同步更新。保留用户指定的分辨率上限，临时限制期间跟随窗口不能突破上限。Relay 使用启动预算，切回直连时按用户目标和主机能力恢复。

Release 发布及 `--session-udp-contracts` 通过。测试在本机 UDP 会话直接调用丢帧回调，关闭选项时保持原上限，开启后两次独立丢帧触发 1080p、5 Mbit/s 限制，随后请求 2160p 仍受限，手动切换 720p 生效。该测试未制造真实网络丢包，实际弱网恢复和 Relay 路径切换仍需联机验证。
再次运行 --saved-editor-contracts 通过，1 条真实 WPF 连接在隔离副本中保存重开，原库字节未变。RelaxDesk.Tests 在沙箱外通过 51,319 项协议、访问、TLS 和本地化集成检查。

### HEVC HDR 协商与 SDR 回退

Windows Avalonia 在 GPU、HEVC、窗口所在显示器 HDR 输出和 Main10 解码探测通过且未启用混合文本增强时才请求 HDR。播放期间每秒复查输出，异常关键帧、失去 HDR 输出、GPU 异常或连续两秒无解码输出时清空保留帧并请求一次 SDR 关键帧，忽略本次连接后续的 HDR 帧。

Release 发布、`--session-udp-contracts`、`--reconnect-gpu-contracts` 和五语言审计通过。HDR 状态测试使用生成的 Main10 PQ 参数集、模拟时钟和输出能力，验证超时、正常恢复、输出丢失、位图模式、截断参数集和迟到帧。回环会话仅验证 SDR 回归。真实 HDR Host 协商、10 位显示、跨屏切换及实际 SDR 回退仍需 HDR 硬件联机验证。

### 编码选择、解码失败与位图显示

标准视频按 WPF 的编码优先级过滤 AV1。手动指定 H.264、HEVC、AV1 时逐帧检查编码，拒绝静默切换。自动模式下 HEVC 或 AV1 解码失败或持续两秒没有输出时，以对应标志请求关键帧，本次连接忽略被拒绝编码的迟到帧。HDR 仍先退回 SDR。关闭 GPU 显示后允许硬件解码到位图，明确选择软件解码时禁用硬解。

Release 发布、`--session-contracts`、登录回归、五语言审计通过。TCP 回环增加双独立显示硬解位图路径，检查主窗口位图帧及两路独立窗口的呈现路径。编码限制、超时、恢复和重复拒绝使用状态测试，未在真实 AV1/HEVC 设备上制造解码故障或验证 Host 收到请求后的码流切换。

### 编辑器三页视觉复核

使用 `--language zh-CN --editor-snapshots <新目录>` 渲染 608×641 模拟配置，逐页对照 WPF。外层滚动条改为全高轨道和圆角滑块，去除上下箭头，保留 10 DIP 滚动区域。调整页签位置、焦点底线、文字抗锯齿、按钮边框和 Relay 摘要。截图仍存在字体粗细、复选框尺寸、部分行距与滑块长度差异，模拟配置无已验证证书。

Release 发布、五语言审计、`--saved-editor-contracts` 通过。新增最小窗口滚动轨道与滑块检查，原有保存重开使用 1 条真实 WPF 连接的隔离副本，源库字节未变。未测跨屏 DPI 和深色主题截图。

### 显示和高级页选项说明与间距

补齐自动画质、GPU 显示、UDP 乱序等待、预测帧双校验的 WPF 提示。调整页签、字段分组、18 DIP 复选框及标签换行空间。608×641 中文模拟配置截图中显示页自适应画质下拉框、允许降低分辨率勾选框和高级页 GOP、校验下拉框、清除按钮的顶部位置与 WPF 样图对齐。字体、下拉框边线和滚动条长度仍有差别。

Release 发布和 `--saved-editor-contracts` 通过，包括提示绑定、复选框尺寸、八种画面模式、五个预设与一条真实 WPF 连接隔离保存重开。未对真实设备截图，未测试各语言实际悬浮弹窗。

### 会话内关键帧间隔建议

编辑器“根据网络状况提示调整关键帧间隔”启用时，标准视频复用 NetworkRefreshAdvisor，按有效网络采样在画面底部显示建议。用户可关闭，或仅为本次会话应用弱网 3 秒、稳定 120 秒的建议。保留当前帧率、码率及分辨率上限，不改设备配置。处理点击时复核建议方向和当前会话。

Release 发布、五语言审计、登录回归和 `--session-udp-contracts` 通过。UDP 首次在模拟键盘输入处失败，随后两次通过。UDP 回环注入弱网及稳定采样，检查过期操作、Host 确认的设置、关闭与冷却。登录测试验证 Deflate 不触发建议，另以模拟提示测试弹窗、关闭及过期点击。未实测真实弱网下从采样到点击应用的完整流程。
