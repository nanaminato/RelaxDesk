# Android 复制文件下载验收

## 可重复的本地检查

在 Windows 仓库根目录使用稳定 .NET 11。Android 安装包构建参数见[后台传输验收](ANDROID-BACKGROUND-UPLOAD.md#如何复跑)。

```powershell
dotnet run --project src/RelaxDesk.Android.Tests -c Release
dotnet run --project src/RelaxDesk.Smoke -c Release -- --mobile-downloads
dotnet run --project src/RelaxDesk.Smoke -c Release -- --file-clipboard-contracts artifacts/clipboard-download
```

- Android 契约检查覆盖文本收发、接收文件清单后再收文本、后台会话和上传任务日志。
- `--mobile-downloads` 在本地 TCP 回环使用 Windows 文件服务和内存接收端。检查未授权拒绝、空清单、排除文件夹、多选、空文件、切换复制内容、源长度改变、进度、取消后上传、撤权、冷启动和拒绝复用过期清单。不会读取当前系统剪贴板。
- `--file-clipboard-contracts` 检查现有 Windows 文件剪贴板、目录边界和分块传输。

## 本次观察

2026-12-20 的 Windows 回环测试通过 14 项移动端双向队列检查和 36 项文件剪贴板契约。80 MiB 的既有剪贴板夹具上传耗时 4.08 秒，下载耗时 4.14 秒。该结果仅代表本机回环。

Android 36 x64 只读模拟器使用独立调试包和进程内合成文件源，真实使用 Android 队列、MediaStore 和文件任务页。按 Home 时 15 MiB 文件仍处于待发布状态，后台完成后读取结果的 SHA-256 为 `3d512edac1681de39ffed7b1b87bf60c927cc296e01481c4c979ec3a6139f777`，与按 1 到 240 的字节值各生成 65536 字节的源数据一致。空文件成功保存，同名文件生成带序号的副本，错误哈希未发布。任务页显示各自状态，分享入口调起系统选择器。此夹具没有走真实桌面登录和会话前台服务。

## 2026-12-20 平板真机验收

设备为 Samsung SM-X510，Android API 36，ARM64 独立包 `com.relaxdesk.viewer.transferqa`。电脑端为 Windows 交互桌面，分辨率 2560×1440，Windows.Graphics.Capture 采集，硬件 HEVC 编码。使用 USB ADB 反向映射承载真实 TCP/TLS 会话。平板核对临时证书指纹，Host 验证设备签名、密码并收到一次本机批准。通过 Windows 系统文件剪贴板放入测试文件，平板通过正式下载确认界面选择文件，上传使用 Android 系统文件选择器。未操作资源管理器的复制菜单。

| 检查 | 实测 |
| --- | --- |
| 初始上传 | 128 MiB 从平板写入 Host 授权目录，11:53:21 完成。 |
| 同一队列 | 文件任务页同时显示已完成的上传、正在下载的大文件、排队的空文件与中文名文件、后加入的第二份上传。 |
| Home 后下载 | 平板桌面在前台，进程号 10970 保持不变，dataSync 前台服务持续运行。11:56:40 至 11:56:57，待发布文件从 970,326,016 增至 1,196,687,360 字节。11:56:59 看到完整的 1,207,959,552 字节。 |
| 后台轮转 | 三项下载完成后，同一连接自动执行第二份上传。Host 在 11:57:01 收到 28,573,696 字节，11:57:06 确认 134,217,728 字节。平板桌面仍在前台。 |
| 主动离开 | 新下载 512 MiB 时选择「继续传输」。11:58:27 已回到电脑列表，后台进度为 219,873,280 字节，11:58:37 增至 347,865,088 字节。11:58:52 Host 记录会话结束，随后确认前台服务退出，重新打开任务页显示全部六项已完成。 |
| 完整性 | 4 次下载、2 次上传均以 Windows Get-FileHash 和 Android sha256sum 逐项比对通过。第二次上传复用相同样本，使用不同文件名。见[校验值](android-tablet-transfer-hashes.csv)及[后台采样](android-tablet-transfer-samples.csv)。 |

首次测试 Host 停止时，临时上传子目录非空导致清理异常。随后已修复并通过非空目录退出检查。本轮测试端口映射、独立包和所有测试文件已清理。结果仅覆盖 USB 转发下的真实平板会话。Wi-Fi、蜂窝切换、设备长时休眠、真实链路性能和手动点击 Explorer 菜单仍需独立验证。

### 复跑独立测试 Host

隔离输出目录的 EXE 启动器两次在临时 PFX 导入处报告访问被拒绝。同一目录、同一用户下，使用 `dotnet RelaxDesk.Host.dll` 可完成临时证书导入和固定证书 TLS 握手。普通源码输出目录的 EXE 也通过。没有定位到具体的 Windows 拒绝策略。仅验收构建关闭应用启动器，直接使用框架依赖的 DLL。普通 Host 的证书存储、权限和认证流程不变。

在 Windows 普通用户的交互桌面执行以下命令，先按项目指南准备同版本的原生库和独立 Android 包。测试命令只在 `RelaxDeskTabletAcceptance=true` 时编入，限制本机回环，最长运行 15 分钟。

```powershell
dotnet build src/RelaxDesk.Host -c Release --artifacts-path artifacts/tablet-transfer/validated `
  -p:RelaxDeskTabletAcceptance=true -p:RelaxDeskNativePath="$PWD/build/native-roles/Release/RelaxDesk.Native.dll"
$dll = 'artifacts/tablet-transfer/validated/bin/RelaxDesk.Host/release/RelaxDesk.Host.dll'
python scripts/test-tablet-transfer-host.py $dll --check
adb devices -l
$serial = Read-Host 'USB 设备序列号'
python scripts/test-tablet-transfer-host.py $dll --serial $serial
```

预检会验证 TLS 绑定及临时目录回收。真机运行时输入仅用于本次的测试密码。平板连接 `127.0.0.1:48200`，用户名 `mobileqa`，核对主机指纹后发起连接。在电脑确认当前设备并输入 `APPROVE`。脚本不会替换已有端口映射。使用真实桌面前关闭私密内容，仅复制测试文件。退出前核对临时上传目录中文件的哈希，Ctrl+C 退出后目录将被删除。

## Windows 与 Android 双机步骤

1. 使用同版 Host 和 Android Viewer，建立认证、加密并获批的交互会话。在 Windows 资源管理器中复制中文文件名、空文件、普通文件和一个目录。确认手机没有自动落盘，文本复制仍可用。
2. 打开「传输 → 下载电脑已复制的文件」。核对名称、大小和跳过文件夹的提示，取消勾选一项，确认只有所选文件进入「文件任务」。在手机上检查 `Download/RelaxDesk`，同名文件应保留两份。用 `Get-FileHash` 和 Android 端 `sha256sum` 对比内容。
3. 复制足够大的文件，开始下载后按 Home，检查前台服务通知和任务进度。回到桌面，再离开并选择「继续传输」，确认最后一个任务结束后会话关闭。用已安装的查看器打开一个支持的文档，并检查分享面板，不必外发文件。
4. 在下载中加入上传，取消下载后确认上传可继续。再分别试验撤权、断网、强制停止独立测试包与冷启动。未校验文件不应公开，旧任务不能在新连接上自动重试。重新复制后应可下载。
5. 在限速链路下分别测量空载、边操作边下载、退到后台下载时的吞吐和控制 RTT P95。记录主机和设备型号、传输路径、网络条件、视频设置和时长。
