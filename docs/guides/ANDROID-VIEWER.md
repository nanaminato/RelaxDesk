# Android 连接端

Android 连接端使用应用名 RelaxDesk，应用标识为 `com.relaxdesk.viewer.probe`。最低支持 Android 10（API 29）。

## 连接与操作

1. 在 Windows Host 中设置登录信息并开始共享。
2. 手机打开「添加电脑」。可手动输入 IP、域名和端口（默认 `48200`），也可从已配置的中继服务器查询 9 位设备 ID。
3. 首次连接时，逐字核对手机和 Host「登录设置」中的 TLS 指纹。一致后点「信任并连接」，再由 Host 批准或按提示输入动态码。指纹不匹配时取消连接。
4. 首帧出现后选择直接触控或触控板模式。旋转屏幕时等画面恢复再继续操作。

Windows 受控端开始共享后，点击「连接二维码」。在 Android 端打开「添加电脑 → 扫描二维码」，并允许相机权限。扫描后可选择一个公布的 IP、已注册的中继设备 ID，或手动输入地址。监听全部 IPv4 或全部 IPv6 时，二维码会列出对应地址族的可用候选，最多 24 个。IPv6 链路本地地址的接口标识只对本机有效，需要在客户端手动输入。二维码不包含密码、一次性验证码或配对令牌。扫码只填写连接信息，连接时仍会按正常流程验证证书、登录并申请 Host 批准。相机帧仅用于本机解码。

## 登录 Windows 后继续控制

先在 Host 的[无人值守设置](SERVICE-SETUP-UI.md#无人值守)授权本机。扫码用于添加连接，仍需核对身份。升级 Android 时保留应用数据。使用自动或 TCP 连接，登录画面走独立无损通道，无需修改日常桌面的视频编码。用 Windows 凭据登录授权账户后，保持会话在前台。启用接续时，原会话会等待桌面，最多 120 秒。取消等待可停止重连。

## 显示、输入与重连

“触控板”模式下，滑动手指会立即更新平板上的光标。轻点、长按右键、双指轻点或双击拖动时，客户端会在按下鼠标键前把宿主机指针移回平板光标所在的位置。即使有人移动了宿主机鼠标，也会按平板显示的位置点击。需要点按手指下方的目标时，切换到“直触”。

连接支持此功能的 Windows Host 并看到画面后，打开会话栏“显示” → “宿主机分辨率”，选择尺寸并确认。此操作会改变宿主机实体屏幕的分辨率，可能短暂闪屏并移动窗口。共享整个桌面时更改主屏。可以在同一菜单提前恢复，Host 在会话断开时也会尝试恢复到首次修改前的尺寸。只需在手机或平板上放大画面时，可直接双指缩放。详见[分辨率与显示器](VIEWER-UI.md#全屏缩放与显示器)。

会话栏“显示”可选择适应屏幕、填充裁剪或视频原始像素，并调节本机保存的触控板灵敏度。“重置”恢复当前显示模式的居中基准。双指缩放和平移时显示相对当前模式的倍率；视频原始像素按收到的视频帧计算，降采样时不等同主机桌面原始像素。详细行为和真机验收见[显示与触控改进](../design/ANDROID-DISPLAY-INPUT.md)。

直连和中继连接都支持记住密码。保存后，从主页点击计算机即可直接连接，连接期间显示进度和返回按钮。中继密码按服务器地址、服务器 UUID、设备 ID、Host 指纹和用户名区分。没有保存密码或连接失败时显示连接信息页。Host 明确拒绝登录时清除对应的旧密码，方便重新输入。支持 Android Keystore 加密保存。如果设备无法使用该方式，界面会明确提供不保存或明文保存选择。

Host 被其他设备占用时，按提示明确确认接管。首次设备仍受 Host 的授权策略约束。当前会话被其他设备接管时，Android 会提示并返回主页。主动断开或取消连接也返回主页。详见[设备信任与接管](SESSION-ADMISSION.md)。

在支持独立 RDP 会话的 Host 上，受信任的 Android 客户端也可以手动确认接管活动的 Windows 远程桌面。外部 mstsc 接回时，Android 显示对应的结束原因并停在连接界面，等待下一次手动连接。

Android 连接端与 Windows 共用[弱网停帧检测和恢复策略](../design/WEAK-NETWORK-RECOVERY.md#windows-与-android-共享策略)。临时断开时，在原会话界面显示重连提示。首帧前不会发送远程输入。使用底部返回列表按钮可终止重试。

已呈现首帧的会话遇到临时断开时，可在原 TLS 指纹下自动重连，最多 5 次、总预算 120 秒。重连请求不能触发接管或重新信任证书。编辑已保存的主机时可以重置证书信任，下次连接需重新核对指纹。修改主机地址或端口后，新端点需要自己的证书确认。

当 Host 为当前连接明确授权锁屏安全注意操作，且 Android 已呈现首帧时，额外按键栏显示 `Ctrl+Alt+Del`。协商实时光标后，Android 从控制通道接收彩色光标样式和可见性，本地触控板位置即时更新。需要 Windows AND/XOR 合成的形状回退为默认箭头。

## 视频传输与画质

「设置」的高级画质选项可设置标准 H.264、H.265、AV1 的 GOP 间隔。新配置默认 120 秒，并优先使用受控电脑的 Intel QSV 渐进刷新。渐进刷新适用于 30、60 或 120 秒 GOP 的 H.264 / H.265 SDR 硬编，码控需为自动或 CBR。AV1 使用长 GOP 和按需关键帧。仅软件、HDR、无损及不支持 QSV 的设备保留各自编码路径。已保存的间隔与特定画质预设可能采用其他值。

「根据网络状况提示调整关键帧间隔」默认开启，与自动画质开关独立。持续弱网时建议 3 秒间隔，网络稳定后建议 120 秒。点击「应用建议」仅调整当前会话，下次连接沿用已保存的设置。需配套升级 Host 与连接端。

在设置中的“视频传输”选择全局策略，下次连接生效。默认“自动”允许 QUIC 与 TCP 之间回退和恢复。“仅 TCP”便于排查 UDP 不稳定的问题。“仅 UDP（QUIC 直连）”需要包含原生 QUIC 库的安装包和支持直连的 Host，无法建立时会提示失败。该选项约束视频路径，控制连接仍可能使用 TCP。

标准画面模式优先使用 H.265（HEVC Main，8 位 4:2:0）。设备需要可用的 MediaCodec 硬件解码器，Host 需要兼容的硬件编码器。两端条件不齐备时使用 H.264。会话中 H.265 解码失败时，Viewer 在原控制连接请求 H.264 关键帧并继续显示。RGB 原画模式保持独立。

会话工具栏的「更多操作 → 显示」设置可切换流量速率单位。默认显示 `kb/s · Mb/s`，也可选择 `KB/s · MB/s`。选择会保存到本机，并适用于指标面板的上行与下行。

标准视频和 RGB 原画均可使用 TCP/TLS 或可用的 QUIC 数据报路径。原画在 UDP 上只接受独立的 Deflate 整帧或分块。详见[弱网恢复](../design/WEAK-NETWORK-RECOVERY.md)。

画质菜单可选帧率上限、H.264 目标码率和自动调节；设置保存在本机。目标不是实际交付值，较高档位需 Host 支持。已有画面、输入及 AudioTrack 播放路径；会话的扩展按键行中可打开“传输”。文件和剪贴板分别协商 QUIC 可靠流，无法使用时保留原有传输路径。

## 文件与剪贴板

<a id="send-to"></a>

### Windows 右键发送

- **从 Windows 右键发送**。两端更新后，从 Windows 被控端窗口启动共享，连接手机或平板并批准文件传输。选中文件或文件夹，右键选择「发送到 → RelaxDesk - 已连接的手机」。Windows 11 可先点「显示更多选项」。此操作只分享选中内容，不改动剪贴板，无需开启传输目录浏览。一次最多 64 项，超出时可以先放进文件夹。所选项目的顶层名称不能重复，路径总长度受 Windows 快捷方式命令行限制。
- **在手机接收**。点会话顶部的「查看」，或从后台通知进入「文件任务」。查看名称、大小和保存位置，按需取消勾选，点「接收」加入队列，也可以拒绝。没有通知权限时可直接进入文件任务页。只保留最近 8 批待接收请求，每批有效期 10 分钟，断开后需要重发。已经加入队列的任务沿用原来的恢复规则。

- **看不到右键入口时**。确认连接的是支持该功能的 Android 客户端，且已通过文件授权。入口由当前用户的被控端窗口在会话中临时创建，正常断开时移除。若系统禁止创建快捷方式，或「发送到」已有同名项，可用下方的复制下载。命令行独立 Host 不创建此菜单项。

### 从手机选择下载内容

- **从电脑下载到手机**。连接后在远程 Windows 资源管理器中选中文件，按 Ctrl+C 或点「复制」。打开手机会话的「传输 → 下载电脑已复制的文件」，核对名称和大小，勾选需要的文件后点「下载」。新版 Host 和 Android 可多选文件及文件夹，每个顶层选择占一个任务。逐层保留子目录、空目录和空文件，不跟随链接。若列表为空，在连接后重新复制并稍等片刻。旧版 Host 只支持普通文件下载，遇到目录时会提示跳过。
- **浏览电脑传输目录**。在 Windows 被控端停止共享，确认「文件传输目录」指向要分享的文件夹，勾选「允许已授权设备浏览并下载此目录及子目录中的文件」后启动共享。该选项默认关闭，更换目录或重开被控端窗口后需重新勾选。开启期间，所有获准使用文件传输和剪贴板文件功能、支持该协议的设备都能读取这个目录。建议选用专门的传输目录。
- **从目录选取文件**。手机连接后打开「更多操作 → 文件与剪贴板 → 浏览电脑传输目录」。点文件夹进入，点上一级返回，点刷新获取变动。点文件或勾选右侧复选框，可在当前目录多选文件和文件夹。切换目录或刷新会清空勾选，点「下载」后可再进入其他目录追加任务。保存路径从所选项开始，不包含上级目录。隐藏项、系统项、链接和内部暂存目录不在可浏览清单中。
- **保存与分享**。文件通过长度和 SHA-256 校验后出现在手机的 `Download/RelaxDesk`。同名文件由系统另存。可在「文件任务」中打开或分享单个文件，文件夹任务显示保存位置。同名目录下的文件按系统同名规则另存。保存的文件会保留在公共下载目录，移除应用不会清除这些文件。

### 上传、后台传输与断点恢复

- **上传**。在「传输 → 上传文件到共享目录」中多选本机文件，上传到 Host 授权目录。不支持直接读取的文件会先暂存到应用私有目录。支持持久上传的主机允许暂停并恢复上传。
- **后台传输**。主页面、会话传输面板和通知均可进入「文件任务」。↑ 表示上传，↓ 表示下载，两者共用队列，最多容纳 64 项。按 Home 后传输继续。主动离开远程桌面时可选「继续传输」，任务结束后会话自动关闭。也可取消单个任务。后台运行受 Android 服务时限和系统资源限制。
- **追加下载**。在远程电脑上复制另一批内容，再次点「更多操作 → 文件与剪贴板 → 下载电脑已复制的文件」。确认后任务进入同一队列。获取清单时大文件会短暂让出通道，之后校验断点继续。已经入队的清单不会被后续复制挤掉，复制之后新增到源目录的文件不会自动加入。
- **暂停和恢复**。在文件任务页点「暂停」或「恢复」。网络中断时，在同一设备重新连接原电脑且获得授权后，运行中的下载会从已验证的断点继续。主动暂停的任务仍需手动恢复。应用进程被回收后，请重新登录，在任务页确认恢复。取消任务会删除当前未发布的部分，文件夹中已校验并保存的文件仍保留。
- **恢复边界**。需要两端都更新。Host 在进程内保存任务清单，每份清单连续 24 小时未访问会过期。Host 重启、原授权失效、源文件被替换或断点校验失败时，请从传输目录刷新并重新选择，或重新复制后下载。单个根目录最多 10,000 个条目（含根），单文件最多 50 GiB。旧主机的下载在文件通道断开后需要重新发起。

- **管理任务**。用「全部 / 下载 / 上传」筛选，进行中和历史记录分组显示。长按文件名可查看完整名称和主机指纹前缀。点右上角电脑图标返回会话，或点会话内的传输进度查看任务。

- 文本可手动发送到电脑或取回会话期间电脑新复制的内容。不会自动读写 Android 系统剪贴板。远端文本暂存在会话内存，断开后清除。

## 声音与连接统计

- 状态面板分别标出视频、控制和音频的路径及协议，音频另显示编码和 Datagram 或 Stream。视频回退显示协商或传输层报告的原因。连接日志中的 file_quic 和 clipboard_quic 表示建连时的协商结果。
- 音质选择自动时双方均需提供 Opus。优先用 QUIC Datagram，协商或报文预算不满足时可使用可靠流。无损音质保留 PCM。检查 audio_first_write 的 codec 和 transport 确认实际音频路径。

实时指标显示应用收发、解码输出、控制 RTT 和阶段耗时。测量物理屏幕延迟请参考[基准方法](../BENCHMARKS.md)。

会话的“实时指标”面板显示当前 Android 应用的上行 `↑` 和下行 `↓` 速率，例如 `↑ 12 kb/s  ↓ 5.4 Mb/s`。该面板默认关闭，可在会话工具栏「更多操作 → 实时指标」中打开或隐藏；同一面板还提供「延迟详情」。它每秒读取一次 Android 应用流量计数并按实际采样间隔换算为比特率。关闭面板或切到后台会暂停采样，恢复后重新取基线。真机验收可在连接后分别观察静止桌面、连续滚动和触控输入时的速率，并检查关闭与重开面板后是否正常恢复。

## 维护界面翻译

Android 翻译存放在 `src/RelaxDesk.Android/Assets/Locales/<语言>.<功能>.json`，每个文件是键到译文的映射。应用按语言合并并缓存，缺失的键回退到英文。新增键时，在 `zh-CN`、`en`、`ja`、`fr`、`es` 的同一功能文件中同步添加，保留格式占位符。新增功能文件无需在代码中登记。

| 功能文件 | 内容 |
|---|---|
| `common`、`settings` | 通用按钮、设置与主题 |
| `devices`、`directory` | 设备管理、二维码、服务器目录与中转 |
| `connection`、`session` | 登录、连接错误、会话菜单与音频 |
| `video`、`input` | 画质、显示、键盘与指针 |
| `transfers`、`diagnostics` | 文件传输、任务、网络指标与诊断 |

运行 `python scripts/test-localization.py` 检查重复键、各语言的分组和占位符。运行 `dotnet run --project src/RelaxDesk.Android.Tests -c Release` 验证应用使用的资源加载逻辑。

## 从源码构建

要给 ARM64 平板或手机安装当前版本，先看[真机打包与覆盖安装](#真机打包与覆盖安装)。

[统一构建入口](BUILD.md)使用仓库固定的 .NET SDK 和 Android workload，目标为 `net11.0-android37.0`。设置 `ANDROID_HOME` 指向含 API 37.0 的 Android SDK，`JAVA_HOME` 指向 JDK 21。运行以下命令检查环境并构建基础 ARM64 APK。基础版不打入可选原生库。

```powershell
./build.ps1 -Android -Check
./build.ps1 -Android
dotnet run --project src/RelaxDesk.Android.Tests -c Release
```

`SkipProbeAssetCheck` 用于仅连接真实 Host 的构建，跳过本地合成素材检查；不跳过认证或 Host 批准。需要本地媒体探针时，先按 `scripts/generate-android-probe.sh` 的环境要求生成素材。安装自行构建的 APK 前检查签名和来源；本页不提供通用发布包或正式签名保证。

在新的 API 36 x86_64 测试模拟器中，可用已构建的 Android x64 APK 和 Windows Host 验证媒体配置握手与会话内调整：

```powershell
python scripts/test-android-emulator.py '<APK>' --serial '<emulator-serial>' --adb '<adb.exe>' --aapt '<aapt.exe>' --api 36 --video-settings-host '<Host.dll>'
```

脚本在本机回环启动合成 Host，以一次性账号完成证书核对和审批，检查 MediaCodec 的 720p 首帧、Host 的 15 FPS 和 2 Mbit/s 初始目标，再通过画质菜单请求 10 FPS 并验证新代次的呈现确认。

将 `--video-settings-host` 换成 `--encoder-fallback-host` 可验收会话内编码回退。Windows Host 需要支持硬件 H.264 编码。合成 Host 在编码四帧后注入故障，脚本核对第 2 代软件回退，以及 Android 呈现后在画质菜单显示的原因。

构建启用 ICE 的 ARM64 APK 时，先在具备 Android NDK、CMake 和 Ninja 的构建环境运行 `scripts/build-android-quic.sh arm64-v8a`。使用以下命令打包，缺少 ABI 对应的 libjuice、QUIC 客户端库或许可证时构建会失败。

也可在 GitHub Actions 手动运行 `RelaxDesk Android ARM64 ICE package`。Linux runner 会记录 NDK 版本，构建并校验 ARM64 APK 的原生库、许可证、16 KiB 对齐和签名。通过后可下载 `relaxdesk-android-arm64-ice` 测试产物，用于真机连接验收。

安装后，在「设置 → 诊断 → 检查原生 ICE 和 QUIC」运行本机自检。该操作用 libjuice 收集回环候选并读取 QUIC 库 ABI。`adb logcat -d -s RelaxDesk:I` 中的 `ice_runtime_check` 可确认结果。自检只访问本机回环，跨设备提名及切换仍需按真机矩阵测试。

对带原生库的 x64 测试 APK，可给 `scripts/test-android-emulator.py` 加 `--require-ice-runtime`。脚本通过诊断菜单触发自检，并等待本次运行的成功结果。APK 缺库、自检失败或没有结果都会使测试失败。

用于原生自检的模拟器可选 API 35、36 或 37，通过 `--api` 指定并核对设备报告的版本。包含真实 Host 连接的 `--quic-host` 测试仍使用 API 36。

手动运行 `RelaxDesk Android emulator smoke` 工作流时，勾选 `native_ice` 即可在 Linux 上构建并安装 x64 原生包，执行原生自检和模拟器测试。ARM64 真机包由独立工作流提供。

ARM64 ICE 构建默认要求 Opus。首次准备需将 Xiph Opus v1.6.1 源码检出至 build/opus/source，构建脚本会校验固定提交。另需先准备好相同 ABI 的 QUIC 和 ICE 库及通知文件。

```powershell
./scripts/build-android-opus.ps1 -NdkDirectory $env:ANDROID_NDK_HOME -Abi arm64-v8a
./build.ps1 -Android -Full
```

Windows 可从 Git Bash 或 MSYS2 运行同一原生构建脚本。将 `ANDROID_NDK_HOME` 指向 Windows NDK，并将原生 Windows CMake、Ninja、MSYS 兼容的 Perl 和 GNU Make 加入 `PATH`。若 Git for Windows 的 Perl 安装缺少核心模块，使用同版本的模块补全其 `PERL5LIB`，路径使用 MSYS 格式。脚本在 Windows 生成的 Ninja 文件中显式通过 Perl 执行 QuicTLS 配置，第三方源仍保持锁定版本。

## 真机打包与覆盖安装

### 1. 先检查 ARM64 原生库缓存

`-Full` 直接打包 `build/android-native/arm64-v8a/` 下的库。旧版 `libjuice.so` 即使架构正确，也可能缺少 `juice_set_address_preference`。在仓库根目录运行以下 PowerShell，按本机安装版本调整 NDK 和 Build Tools 路径。

```powershell
$ErrorActionPreference = 'Stop'
$env:ANDROID_NDK_HOME = "$env:ANDROID_HOME/ndk/30.0.16248370"
$bt = "$env:ANDROID_HOME/build-tools/36.0.0"
$env:RELAXDESK_READELF = "$env:ANDROID_NDK_HOME/toolchains/llvm/prebuilt/windows-x86_64/bin/llvm-readelf.exe"
$native = 'build/android-native/arm64-v8a'
$meta = Get-Content "$native/libjuice-build.txt" -Raw | ConvertFrom-StringData
$patch = Get-FileHash third_party/libjuice/patches/0001-address-family-preference.patch
$ndk = Get-FileHash "$env:ANDROID_NDK_HOME/source.properties"
if ($meta.abi -ne 'arm64-v8a' -or $meta.patch -ne $patch.Hash -or
    $meta.toolchain -ne $ndk.Hash -or
    !(Select-String -Path scripts/build-android-quic.sh -SimpleMatch " $($meta.revision) https://github.com/paullouisageneau/libjuice.git" -Quiet)) {
    throw '请重新准备 ARM64 原生库'
}
foreach ($lib in 'libjuice.so', 'librelaxdesk_quic_client.so', 'libopus.so') {
    if (!(Test-Path "$native/$lib" -PathType Leaf)) { throw "缺少 $lib" }
}
$exports = & $env:RELAXDESK_READELF --wide --dyn-syms "$native/libjuice.so"
if ($LASTEXITCODE -or !($exports -cmatch '\bGLOBAL\s+DEFAULT\s+\d+\s+juice_set_address_preference\s*$')) {
    throw 'libjuice 缺少地址选择接口'
}
```

如果清单缺失、版本不符、缺少导出或 QUIC 原生代码有变更，按[从源码构建](#从源码构建)运行 `scripts/build-android-quic.sh arm64-v8a`，缺少 Opus 时运行对应构建脚本。若设置过 `RELAXDESK_ANDROID_STAGE`，确认完整库、清单与许可证都已放入上面的默认目录。重新检查后再打包。

### 2. 校验最终签名包

继续在同一 PowerShell 会话运行。必须传入 `-ReadElf` 才会逐项检查托管代码调用的原生函数。Python 对齐检查也需要 `RELAXDESK_READELF`。任一检查失败时停止安装，修复后重新打包和校验。

```powershell
./build.ps1 -Android -Full
$apk = 'build/arm64-ice-package/bin/RelaxDesk.Android/release_android-arm64/com.relaxdesk.viewer.probe-Signed.apk'
./scripts/verify-android-ice-package.ps1 -Apk $apk -Abi arm64-v8a -ReadElf $env:RELAXDESK_READELF
python scripts/check-android-apk-pages.py $apk "$bt/zipalign.exe"
if ($LASTEXITCODE) { throw '16 KiB 对齐检查失败' }
& "$bt/apksigner.bat" verify --print-certs $apk
if ($LASTEXITCODE) { throw '签名校验失败' }
$expected = (Get-FileHash $apk).Hash
adb devices -l
```

### 3. 按设备覆盖安装并核对哈希

按型号确认目标设备。对每台设备分别使用本次 `adb devices -l` 显示的序列号，包括无线连接的完整名称。以下示例适用于 Android 主用户 0 的单 APK 安装。使用同一签名覆盖安装，遇到签名冲突先找回匹配的签名密钥，避免卸载或清除数据导致配对密钥丢失。

```powershell
$serial = Read-Host '目标设备序列号'
adb -s $serial install --user 0 -r $apk
if ($LASTEXITCODE) { throw '覆盖安装失败' }
$base = (adb -s $serial shell pm path --user 0 com.relaxdesk.viewer.probe) -replace '^package:', ''
if ($LASTEXITCODE -or !$base -or @($base).Count -ne 1) { throw '无法确定已安装 APK 路径' }
$actual = ((adb -s $serial shell sha256sum $base) -split '\s+')[0]
if ($LASTEXITCODE -or $actual -ne $expected) { throw '设备 APK 哈希不符' }
"$serial SHA-256 $actual"
```

同版本号覆盖时以哈希确认更新。记录签名证书类型，Release 构建仍可能使用 Android Debug 证书。原生库加载、UDP 视频升级及切网恢复另做真机验收。

连接失败时先核对两端版本、Host 日志、证书和批准状态。排障资料见[诊断指南](DIAGNOSTICS.md)。
