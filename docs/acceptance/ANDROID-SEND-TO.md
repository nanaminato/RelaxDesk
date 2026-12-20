# Windows 右键发送到 Android 验收

测试日期为 2026-12-20。操作步骤见[手机文件传输](../guides/ANDROID-VIEWER.md#send-to)。

## 本地复跑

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

- Windows Shell 测试使用真实的临时 `.lnk`、Unicode 文件名、空格、文件夹和发送助手。验证参数、当前用户管道、清理及同名项保护。Host Shell 四种主题和窄窗口布局检查通过。
- 73 项回环传输检查通过。其中新增 20 项覆盖右键发送的清单上限、无效通知、独立剪贴板历史、权限范围、预览不入队、过期、淘汰、会话清理及入队后仍能下载。
- Android 契约、31,293 项核心集成检查、标准 ARM64 APK 的签名、16 KiB ZIP 对齐及 ICE、QUIC、Opus 依赖检查通过。

## 平板真机

使用三星 SM-X510、Android 16 和独立测试包。Windows 临时 Host 仅监听回环地址，USB 反向转发 TCP/TLS。核对临时证书指纹，通过口令、设备证明和会话审批。源文件放在授权传输目录之外，使用正式 HostShell 的 `--send-to` 入口和本次连接协商的会话端点发起。两次会话均记录了入口就绪和结束事件。

| 检查 | 结果 |
| --- | --- |
| 拒绝首批文件 | 任务页保持为空，下载目录中没有该文件 |
| 混选文件夹及 512 MiB 文件 | 在平板查看和确认后进入同一队列，保留嵌套目录 |
| 暂停、回传和恢复 | 停在 91.44 MiB，回传嵌套文本完成后从 95,879,168 字节续传 |
| 应用进入后台后发送下一批 | Android 通知管理器记录了请求通知，返回后手动确认，未自动下载 |
| 筛选和浏览 | 切至上传筛选时下载任务隐藏，浏览授权目录能看到上传的文件 |
| 更新界面后重新连接 | 竖屏预览两项，只接收 256 MiB 文件，另一项未落盘。任务页保留前一会话的历史记录 |

以下文件分别在 Windows 和 Android 上计算 SHA-256，逐项一致。嵌套文本上传回 Windows 后也一致。

| 文件 | 字节 | SHA-256 |
| --- | ---: | --- |
| RDSendQA-data.bin | 536870939 | `70F6C7F4EE0955CF0833D3DD9A3BA9387AAF5068237C6753DF4686FB8BEBE42C` |
| RDSendQA-folder/inside/RDSendQA-test.txt | 38 | `B7ABBEE1C09FBE31C29863C60C760B0BB745C48FADDA036B53EAA9C9F6457DBB` |
| RDSendQA-note.txt | 16 | `9608A44B72706592DF2EFEF3EACE0A0A64CE8521207A60E5311FAFD0112ADF91` |
| RDSendQA-final.bin | 268435487 | `29A62FCEF62EB5731F5D0DF902B910F4CB83A371DD7AF4CE4968580CA2049CB7` |

临时 Host 已正常退出，USB 转发、测试包及测试数据已清理，原客户端保留。未在用户的真实「发送到」目录安装测试快捷方式，未手动点击资源管理器菜单。Shell 快捷方式与手机链路分别验证。上述传输数据用于检查正确性，不代表公网性能。
