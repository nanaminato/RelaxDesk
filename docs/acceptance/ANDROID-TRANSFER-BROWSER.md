# Android 远程传输目录浏览验收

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

- Windows 回环测试使用真实文件通道和内存接收端。新增 23 项目录检查覆盖默认拒绝、缺少协商、非法路径、隐藏项和暂存目录、跨页列表、失效选择、批量失败回滚、清单权限、路径裁剪、目录替换及队列来源。原有 14 项剪贴板下载及 16 项固定清单和断点恢复检查也通过。
- 原有 Windows 文件剪贴板 36 项契约通过。80 MiB 文件在本机 TCP 回环的上传耗时 4.08 秒，下载耗时 4.13 秒，SHA-256 一致。
- Release 构建、Android 契约测试、31,125 项核心集成检查通过。标准 ARM64 APK 通过签名、16 KiB ZIP 对齐及 ICE、QUIC、Opus 包检查。

## 三星 SM-X510 平板实测

2026-12-20，Android 16。使用独立包名的 ARM64 Release 客户端，USB 反向转发到仅监听本机回环的 Windows 测试 Host。通过临时口令、TLS 指纹核对、设备证明及会话审批连接。验收构建显式启用临时传输目录，可用 `-p:RelaxDeskTabletAcceptance=true` 构建 Host 后指定 `--tablet-transfer-fixture --browse`。此入口仅在验收构建有效，沿用测试夹具的标准输入凭据和审批流程。正常使用时在 Windows 被控端界面授权。

| 操作 | 实测结果 |
| --- | --- |
| 打开目录、进入子目录和空目录、返回及刷新 | 仅显示可见目录，暂存项未出现。新增文件后刷新，子项由 3 个变为 4 个 |
| 多选一个文件夹和一个大文件 | 生成两个顶层下载任务，保留文件夹内的 `inside` 子目录，未带入上级目录 |
| 暂停大文件并上传刚下载的嵌套文件 | 暂停时显示 124.63 MiB，文件夹下载及上传均完成，三项同页可见 |
| 恢复并在传输中再次浏览、追加文件 | Host 首次恢复偏移为 130,678,784 字节。追加后从 338,427,904 字节继续，新增项排队 |
| 按 Home 回到桌面 | 后台临时文件从 339,083,264 增至 800,980,992 字节。未返回应用前，大文件和追加文件均已发布，哈希一致 |
| 竖屏重连，复测系统返回键、全选及清空 | 从二级目录返回父目录。全选显示 4 项，清空后选择单个文件并下载。任务页共 4 个下载、1 个上传，全部完成 |

| 文件 | 字节数 | Windows 和 Android 一致的 SHA-256 |
| --- | ---: | --- |
| RDBQ-big.bin | 805306399 | `66B4CA7D6A9FEA01FB2E573E598797C3E9BD5B5A1561F0F3E5266733D24291EC` |
| RDBQ-folder/inside/RDBQ-nested.txt（含回传） | 25 | `344DE779167FA5346F63E7AB94FB2B3FDB4DCC6F44FBF77A668A1094FB606D2A` |
| RDBQ-more.txt | 18 | `0F23E1E095A748316308801044241A6AAB298CFB52D08D6C127A6FF0F3D98938` |
| RDBQ-note.txt | 22 | `78B37D9EA81DCC2855BCD4FAB830FF830978C5938E4A3165AE2A5CB47DD5B216` |

出现系统返回键直接关闭浏览器后，修改对话框取消处理并在原平板重装复测。大文件传输使用修正前的界面，修正后复测了导航和单文件下载。测试结束已关闭临时 Host、移除 USB 转发和测试包并清理测试文件。原有客户端未覆盖。

## 强制停止后离线进度复测

2026-12-20 在三星 SM-X510（Android 16）覆盖安装修复版 ARM64 APK，使用已安装的 Windows Host 0.5.1220.1352、独立测试账号与 USB 回环连接。下载一个包含两份文件的文件夹，在第二份文件传输时强制停止客户端进程。

1. 在平板核对已发布文件为 5,243,007 字节，当前未发布文件为 88,670,208 字节。后者的 SHA-256 与电脑源文件相同长度的前缀一致。
2. 重启应用，在尚未连接电脑时直接打开「文件任务」。显示 89.56 MiB / 645.00 MiB（14%），与磁盘合计 93,913,215 字节按两位小数显示的结果一致。
3. 重新连接并恢复，Host 记录第二份文件的起始偏移为 88,670,208 字节。两个文件完成后分别为 5,243,007 和 671,088,671 字节，SHA-256 均与电脑一致。

启动时只读查询当前任务和清单条目对应的待发布文件长度。若文件无法读取、条目不匹配或长度异常，保留日志记录。显示进度不替代续传时的前缀校验。可运行上方 Android 契约与 Windows 回环测试覆盖此行为。

## 验收边界

平板使用 TCP/TLS 和独立临时目录，未实测公网、弱网或长时间锁屏。权限关闭、目录替换、令牌越权和失效清单由 Windows 回环验证。正式 Host Shell 已编译，本轮未手动点击正式设置开关。测得的字节偏移用于验证断点恢复，不代表网络吞吐基准。
