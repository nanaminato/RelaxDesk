# Android 剪贴板文件下载

| 验收项 | 结果 |
| --- | --- |
| 多选文件和目录，保留中文名、空目录和空文件，校验文件内容 | 通过 |
| 暂停后多次复制、追加下载和取消首项时保留原队列 | 通过 |
| 后台断线重连、进程重启后手动续传 | 通过 |
| 上传和下载共用队列，选择「继续传输」后完成任务并关闭会话 | 通过 |

## 未测试

- 手动操作资源管理器菜单，检查同名文件、打开与分享、旧版兼容及设备撤权。
- Wi-Fi 与蜂窝切换、长时间休眠、清单 24 小时过期边界及实际链路吞吐和控制延迟。

## 自动检查

在 Windows 仓库根目录使用稳定 .NET 11。Android 安装包构建参数见[后台传输验收](ANDROID-BACKGROUND-UPLOAD.md#如何复跑)。

```powershell
dotnet run --project src/RelaxDesk.Android.Tests -c Release
dotnet run --project src/RelaxDesk.Smoke -c Release -- --mobile-downloads
dotnet run --project src/RelaxDesk.Smoke -c Release -- --file-clipboard-contracts artifacts/clipboard-download
```

## 运行独立测试 Host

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
2. 打开「传输 → 下载电脑已复制的文件」。核对文件名、大小和文件夹标识，取消勾选一项，确认只有所选文件进入「文件任务」。在手机上检查 `Download/RelaxDesk`，同名文件应保留两份。用 `Get-FileHash` 和 Android 端 `sha256sum` 对比内容。
3. 复制足够大的文件，开始下载后按 Home，检查前台服务通知和任务进度。回到桌面，再离开并选择「继续传输」，确认最后一个任务结束后会话关闭。用已安装的查看器打开一个支持的文档，并检查分享面板，不必外发文件。
4. 在下载中加入上传，取消下载后确认上传可继续。再分别试验撤权、断网、强制停止独立测试包与冷启动。未校验的文件不应公开。断线后原设备重新获批应能从断点恢复，主动暂停或冷启动需人工点击恢复。撤权或切换设备不能继续读取。主机清空清单后重新复制才能创建新任务。
5. 在限速链路下分别测量空载、边操作边下载、退到后台下载时的吞吐和控制 RTT P95。区分传输路径、网络条件、视频设置和时长。
