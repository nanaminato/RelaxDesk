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

本机合成 Host 启动时 Windows 拒绝导入临时 PFX。以下真实设备组合仍需验收。

## Windows 与 Android 双机步骤

1. 使用同版 Host 和 Android Viewer，建立认证、加密并获批的交互会话。在 Windows 资源管理器中复制中文文件名、空文件、普通文件和一个目录。确认手机没有自动落盘，文本复制仍可用。
2. 打开「传输 → 下载电脑已复制的文件」。核对名称、大小和跳过文件夹的提示，取消勾选一项，确认只有所选文件进入「文件任务」。在手机上检查 `Download/RelaxDesk`，同名文件应保留两份。用 `Get-FileHash` 和 Android 端 `sha256sum` 对比内容。
3. 复制足够大的文件，开始下载后按 Home，检查前台服务通知和任务进度。回到桌面，再离开并选择「继续传输」，确认最后一个任务结束后会话关闭。用已安装的查看器打开一个支持的文档，并检查分享面板，不必外发文件。
4. 在下载中加入上传，取消下载后确认上传可继续。再分别试验撤权、断网、强制停止独立测试包与冷启动。未校验文件不应公开，旧任务不能在新连接上自动重试。重新复制后应可下载。
5. 在限速链路下分别测量空载、边操作边下载、退到后台下载时的吞吐和控制 RTT P95。记录主机和设备型号、传输路径、网络条件、视频设置和时长。
