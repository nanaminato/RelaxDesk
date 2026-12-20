# Android 传输目录浏览

| 验收项 | 结果 |
| --- | --- |
| 进入子目录和空目录、返回上一级、刷新 | 通过 |
| 多选目录和文件，保留相对路径并过滤内部暂存项 | 通过 |
| 暂停下载期间上传文件，恢复后核对内容 | 通过 |
| 进程重启后离线进度与待发布文件长度一致，重连续传后内容一致 | 通过 |

## 未测试

- 在正式 Host 设置中手动开启和关闭浏览，复查目录替换、撤权、失效清单与越权访问。
- 在公网、弱网和长时间锁屏后恢复下载，核对文件前缀和最终内容。

## 使用范围

操作说明见[Android 连接端指南](../guides/ANDROID-VIEWER.md)。手机可浏览已授权目录、进入子目录、返回上一级、刷新和多选下载。左侧点文件夹进入，右侧勾选整个文件夹。勾选仅对当前目录有效。上传、剪贴板下载和目录下载使用同一任务队列。浏览器不提供删除、重命名、任意路径访问或额外监听端口。

## 自动检查

在 Windows 使用稳定 .NET 11 和已构建的项目原生库。平板测试包的构建环境见[后台传输验收](ANDROID-BACKGROUND-UPLOAD.md)。

```powershell
dotnet build RelaxDesk.sln -c Release
dotnet build src/RelaxDesk.HostShell -c Release
dotnet run --project src/RelaxDesk.Tests -c Release --no-build
dotnet run --project src/RelaxDesk.Android.Tests -c Release
dotnet run --project src/RelaxDesk.Smoke -c Release -- --mobile-downloads
dotnet run --project src/RelaxDesk.Smoke -c Release -- --file-clipboard-contracts artifacts/browser-qa/clipboard
```

验收构建可启用 `-p:RelaxDeskTabletAcceptance=true`，使用 `--tablet-transfer-fixture --browse` 共享临时目录。正式使用时由 Host 用户在设置中授权。
