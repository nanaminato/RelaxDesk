# 嵌套虚拟机文本输入验收

2026-12-26 在 Windows 上使用 .NET SDK 11.0.100，基线为 `main` 的 `b1ee04f8`。对应[评审任务](../design/NESTED-VM-TEXT-INPUT-REVIEW.md)与[使用说明](../guides/INPUT.md)。以下通过项均为自动化测试。没有向实际桌面注入按键或读写系统剪贴板。

## 自动化结果

| 评审项 | 通过的检查 | 边界 |
| --- | --- | --- |
| P1-1 焦点 | 长 ASCII 末尾加 Emoji、显式及旧版 Unicode 在目标变化时零发送。缺失句柄、线程、进程、布局或代次拒绝。扫描码批间失焦只提交第一批 | 复核到 SendInput 仍有竞态，不能保证目标收到字符 |
| P1-2 修饰键 | 每批最多 4 个测试事件，模拟 Ctrl、Shift、Alt、Win、Caps Lock 和可信度变化。短写、释放失败与下一次清理只释放本次尚未释放的合成键，保留既有远端 Ctrl | 模拟按键状态和发送器 |
| P1-3 剪贴板 | 延迟确认、写入失败、撤权、错误请求 ID、错误序号、乱序及重复回执、8 秒超时、断线和重连不重放。本机另行复制保持不变，WPF 编辑框保留新草稿 | TCP 回环和内存剪贴板，另测 TLS 附件协商 |
| P2-4 Caps Lock | en-US 开、关和未知状态，稳定数字保留、字母回退。fr-FR 不稳定数字回退。另测 de-DE、ja-JP 布局 | 生产路径仅同一目标线程采信 GetKeyState。跨线程双状态验证，不推断 Guest |
| P2-5 桌面 | 打开桌面切换监听，调用生产代次更新方法两次，模拟返回同一窗口后拒发第二批。服务另按 Worker epoch 复核 | 未实际切换安全桌面，WinEvent 通知可能延迟。无法采样或监听时拒绝文本计划 |
| P2-6 VirtualBox | 通用 Qt 控制台候选、设置、工具栏、编辑框和文件选择器均不自动走扫描码，保留手动模式 | 尚无实测焦点类与祖先组合，未开启自动识别 |
| P2-7 反馈 | 普通 Host 的拒绝、部分提交、Unicode、扫描码及恢复。WPF 过滤旧会话、旧弹窗、错序与重复。Android 按线上序号过滤并保留独立失败。提升与服务 IPC 均只确认管道结束，转发后报告未知 | Worker 以内存流验证。未启动管理员进程或系统服务 |

## 协议与兼容

- 既有 `input-v2` 和 `text-injection-policy-v1` 不变。未协商策略时省略 TextMode，保留 Unicode。旧 Worker 不支持策略或锁定控制台时不启用策略。新端在策略之上协商 `text-injection-result-v1`，沿用 `text-injection-status-v1` 和原输入序号。旧端只使用旧状态集合。新端可额外区分 `rejected`、`partial`、`unicode`、`unknown`。Host 在授权锁外顺序写回。提升和服务 Worker 的就绪格式不变。
- `clipboard-text-write-v1` 独立协商，要求本次会话的 `clipboard.text` 授权和绑定的富剪贴板通道。请求使用随机 Origin 和会话递增 Revision，独立于普通同步时钟。每次只允许一个请求在途。Host 在剪贴板线程复核授权和 1024 个 UTF-16 单元的输入限制，单次写入并标记回声，成功后才回复 `clipboard-text-written-v1`，拒绝使用 `clipboard-text-rejected-v1`。回执无正文，不作为清空剪贴板的操作。超时或断线结果未知，不重放。普通剪贴板同步保留原大小限制与行为。
- 用 TLS 测试端分别模拟无能力、仅有输入策略、同时具备详细结果与剪贴板回执的 Host。旧 Viewer、旧 Worker 通过缺省字段和能力组合模拟，未进行旧发布包交叉实测。未协商回执时，编辑框隐藏远程剪贴板动作，Android 的普通分享仍可排队且明确提示未确认。

## 复测命令

在已还原依赖的仓库根目录用 PowerShell 运行。Windows Release 和 Android Debug 构建均为零警告、零错误。Android 构建跳过缺失的合成视频探针资源。

```powershell
dotnet build RelaxDesk.sln -c Release --no-restore
dotnet src/RelaxDesk.Smoke/bin/Release/net11.0-windows/RelaxDesk.Smoke.dll --input-contracts
dotnet src/RelaxDesk.Viewer/bin/Release/net11.0-windows/RelaxDesk.Viewer.dll --input-ui-contracts
$tests = 'src/RelaxDesk.Tests/bin/Release/net11.0/RelaxDesk.Tests.dll'
dotnet $tests --core
dotnet $tests --clipboard-recovery-tls
dotnet $tests --unified-session
dotnet run --project src/RelaxDesk.Android.Tests -c Release --no-restore
dotnet build src/RelaxDesk.Android -c Debug -f net11.0-android37.0 -p:SkipProbeAssetCheck=true --no-restore
```

- Windows 非注入契约 165 项，WPF 输入 113 项。
- 核心 35,472 项，含输入协议 223 项、富剪贴板 149 项、服务桌面 51 项。TLS 剪贴板恢复 43 项，TLS 会话 45 项。
- Android 托管测试通过，含键盘输入引擎 171 项、外接输入 323 项及手动剪贴板检查。未运行 Android 真机或 Surface 解码。
- 未采集输入到发光延迟、吞吐或 MSTSC 对照数据。

## 待实机验证

当前没有配置获授权的双机、Android 控制端与下列 Guest 组合。每个单元均待测，实际版本、字符一致性、提示与按键残留尚无实测值。

| Windows Host 目标 | Windows Viewer | Android Viewer | 预期路由 |
| --- | --- | --- | --- |
| VMware Workstation / Player 控制台 | 待测 | 待测 | 匹配控制台且映射安全时自动扫描码 |
| VirtualBox 控制台 | 待测 | 待测 | 自动 Unicode，手动扫描码优先仍需通过映射检查 |
| Hyper-V VMConnect | 待测 | 待测 | 匹配控制台且映射安全时自动扫描码 |
| 嵌套 MSTSC | 待测 | 待测 | 匹配控制台且映射安全时自动扫描码 |
| 普通应用、设置、工具栏、文件选择器 | 待测 | 待测 | 自动 Unicode，焦点变化停止 |
| 管理员窗口、服务 Worker、UAC 往返 | 待测 | 待测 | 遵守原授权和桌面边界，转发结果未知，旧计划不续发 |

每次记录 Host、Viewer、Worker、虚拟化软件与 Guest 版本，双方键盘布局、Caps Lock、模式、共享剪贴板开关、预期与实际路由、字符是否一致、提示、残留键及清理结果。只记录结果，不写入输入内容或剪贴板快照。

1. 在空白编辑器使用合成英文大小写、数字、标点、中日文、Emoji、换行和 Tab，分别测试自动、扫描码优先、Unicode。换行与 Tab 整段回退，不转成物理按键。
2. 对照 en-US、de-DE、fr-FR、ja-JP 及 Host 与 Guest 不同布局。长文本发送中切焦点、切桌面再返回、按住修饰键、切换 Caps Lock。检查部分提交和按键残留。
3. 分别关闭和开启 Guest 剪贴板共享，在回执前另行复制、撤权、断网并重连。核对本机、远端 Windows、Guest 三处结果，确认没有自动粘贴或重发。
4. 分别替换为旧 Viewer、Host 和 Worker，检查协商、显示器切换后重新打开输入框、权限撤销及会话断开。不要在真实密码框或生产终端测试。
