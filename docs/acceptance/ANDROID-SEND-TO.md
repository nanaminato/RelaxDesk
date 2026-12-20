# Windows 右键发送到 Android

| 验收项 | 结果 |
| --- | --- |
| 拒绝接收后不创建任务、不保存文件 | 通过 |
| 混选文件和文件夹，按勾选范围接收并保留子目录 | 通过 |
| 暂停下载、上传已接收文件、恢复下载并核对内容 | 通过 |
| 后台通知、手动确认、任务筛选和重连后查看历史 | 通过 |

## 未测试

从正式 Host 窗口启动共享，在资源管理器实际点击「发送到」，核对手机收到的清单。断开后检查临时入口是否移除。

操作见[手机文件传输](../guides/ANDROID-VIEWER.md#send-to)。已验证的接收流程从发送助手入口开始。

## 自动检查

在 Windows 交互式桌面使用稳定 .NET 11 和项目原生库。Host Shell 测试会短暂显示测试窗口，快捷方式仅在临时目录中创建。

```powershell
dotnet build RelaxDesk.sln -c Release
dotnet build src/RelaxDesk.HostShell -c Release
dotnet src/RelaxDesk.HostShell/bin/Release/net11.0-windows/RelaxDesk.HostShell.dll --send-to-contracts
dotnet src/RelaxDesk.HostShell/bin/Release/net11.0-windows/RelaxDesk.HostShell.dll --layout-contracts artifacts/sendto-qa/layout
dotnet run --project src/RelaxDesk.Smoke -c Release -- --mobile-downloads
dotnet run --project src/RelaxDesk.Android.Tests -c Release
dotnet run --project src/RelaxDesk.Tests -c Release --no-build
```
