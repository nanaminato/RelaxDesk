# 虚拟显示器与隐私共享

[#19](https://github.com/nanaminato/RelaxDesk/issues/19) 的虚拟显示器使用 Windows IddCx，在当前交互桌面添加一个会话专用输出。临时仅观看属于目标外。

## 构建和签名

需要 x64 MSVC、Windows SDK 26100 和含 IddCx 1.6、UMDF 2.25、StampInf、Inf2Cat 的 WDK。可使用经 NuGet 签名验证的 `Microsoft.Windows.WDK.x64` 10.0.26100.6584，将其解包后的 `c` 目录传给构建脚本。

```powershell
./scripts/build-virtual-display-driver.ps1 -WdkDirectory build/virtual-display-wdk/x64/c -OutputDirectory build/virtual-display-driver-submission
```

脚本从固定提交 `d5569c08aa2818c6240744bb47a00f67f20fdb54` 准备微软 IddCx 示例，生成单输出 x64 驱动。Windows 10 2004 及更新版本使用 INF 的 WUDFRd 服务段，Windows 11 使用系统自带 WUDFRd INF。驱动源码仍按样例的 MS-PL 提供，输出目录保留其许可证和源提交。[微软样例](https://github.com/microsoft/Windows-driver-samples/tree/d5569c08aa2818c6240744bb47a00f67f20fdb54/video/IndirectDisplay) · [微软 WUDFRd 文档](https://learn.microsoft.com/en-us/windows-hardware/drivers/wdf/adding-the-reflector)

构建输出包含 DLL、INF、PDB、未签名 CAT 和包含这四个文件的签名提交 CAB。用于标准 Windows 客户端实机的下一步是由发布者使用其 EV 代码签名证书签署 CAB，向 Microsoft Partner Center Hardware Dashboard 提交，并取回微软签名后的驱动包。使用 Hardware Dashboard 的适用流程，公开发行所需的 HLK/WHCP 要求另行核对。[微软签名提交流程](https://learn.microsoft.com/en-us/windows-hardware/drivers/dashboard/code-signing-attestation)

收到签名后的包后，从管理员 PowerShell 执行安装。脚本使用 Windows SDK 的 SignTool 核对驱动签名、目录成员以及 RelaxDesk 硬件 ID，再将驱动暂存到 Windows 驱动存储。

```powershell
./scripts/install-virtual-display-driver.ps1 -DriverDirectory <签名包解压目录> -VerifyOnly
./scripts/install-virtual-display-driver.ps1 -DriverDirectory <签名包解压目录>
```

设备实例由 Host 在会话时创建，签名驱动仅需先暂存到驱动存储。常规 Host 安装包不自动安装该驱动。每次创建临时设备时，Host 界面请求 UAC 提权。使用当前交互账户的管理员令牌批准，以便同一账户的专用管道完成进程校验。负责监听网络和采集的 Host 沿用普通权限。

## 使用和恢复

1. 在 Host 的已解锁物理控制台选「新建虚拟显示器并共享」或「开始隐私共享」，确认并批准 UAC。服务输入模式当前不提供这两个入口。
2. Windows 创建一个临时扩展输出。建立连接、批准设备后，Viewer 只接收与临时输出设备身份匹配的画面。隐私共享等首个已获批会话成功发送虚拟屏的首帧后才停用其他输出。该事件来自 Host 的媒体发送端。
3. 结束会话、停止共享或退出 Host 时，独立恢复进程回放启动前已验证的显示拓扑，并释放设备句柄。Host 界面异常退出时，管道断开也触发恢复。Windows 拒绝旧拓扑时，恢复进程请求系统已保存的显示配置。临时切换不写入 Windows 显示配置数据库。
4. 在 Host 实体键盘按 `Ctrl+Alt+Shift+F10` 可触发独立的显示恢复，即使 Host 界面未响应。物理输出恢复后共享停止。此快捷键由恢复进程在更改任何显示路径之前注册。虚拟显示共享结束后重新开启需要再次本机确认。

## 测试

在已暂存驱动且处于解锁状态的测试机上，从交互控制台以管理员身份运行 `RelaxDesk.HostShell.exe --virtual-display-lab`。验证程序会切换活动显示输出，并在正常停止、管道断开、测试租约进程被终止及恢复进程被终止后核对原拓扑。

2026-12-08，Windows 11 Home 26300 VMware 虚拟机在测试签名模式下完成驱动暂存和虚拟屏创建。扩展模式和隐私模式均通过正常停止及管道断开验证，原 VMware 显示拓扑恢复，临时虚拟输出移除。隐私模式下 Windows 仅报告虚拟输出为活动路径。Host 使用的原生采集后端在切换前后均采集到 2560 × 1440 像素帧，切换后 GDI 也采集到了同尺寸画面。强制终止持有管道的测试租约进程后，独立恢复进程也恢复了原拓扑。

实体机验收需使用微软签名的驱动。先用 `RelaxDesk.HostShell.exe --virtual-display-preflight` 核对快照，再验证真实 Viewer 连接及首帧切换、实体显示器停用与恢复、键鼠屏蔽和紧急快捷键。虚拟机也通过了恢复进程被强制终止后的 Host 快照恢复。实体机的锁屏、多显示器、热插拔和恢复进程异常退出需要分别验收。

生产 Host 的传输验收可在同一测试控制台运行 `RelaxDesk.HostShell.exe --virtual-display-host-lab <RelaxDesk.Host.exe>`。此命令要求测试账户尚未配置 Host 登录，使用一次性密码验证器和独立设备密钥，监听 TCP 回环地址，并在退出时清理密码验证器。上述虚拟机通过了密码认证、设备审批、首帧事件、隐私切换、同一连接接收新拓扑和首个关键帧，以及恢复原显示拓扑。附加 `<RelaxDesk.Viewer.exe>` 可运行 WPF 呈现验收。同一虚拟机内的全屏 WPF Viewer 已通过测试，在隐私切换后呈现第 2 代显示拓扑的 2560 × 1440 画面，停止后恢复原显示。
