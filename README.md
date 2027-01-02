# RelaxDesk

简体中文 · [English](README-en.md) · [文档导航](docs/README.md)

用 Windows 电脑或 Android 手机、平板远程操作另一台 Windows 10/11 电脑。支持家庭版。两端看到的是同一个物理桌面，受控端可以随时停止共享。日常连接无需开启 Windows 远程桌面服务。

> **实验版**。请使用版本匹配的 Host 和 Viewer。默认 Windows x64 包需要 .NET 11 桌面运行时。部署前请查看[验收结果与未测试项](docs/acceptance/PHYSICAL-ACCEPTANCE.md)。

## 首次连接

两台设备先接入同一局域网。在要被操作的 Windows 电脑上安装 **Host**，在发起连接的设备上安装 **Viewer**。[Windows 安装与升级](docs/guides/EXE-INSTALLERS.md) · [Android 连接说明](docs/guides/ANDROID-VIEWER.md)

![首次连接流程。Host 开始共享，Viewer 添加电脑，核对完整指纹，最后由 Host 批准或输入动态码。](docs/images/first-connection.svg)

### 1. 在受控电脑上开始共享

1. 打开 **RelaxDesk Host**。使用便携包时先完整解压，再运行 `Start-RelaxDesk-Host.cmd`。
2. 在「连接」页点击「设置登录信息」，打开「登录设置」。保存 RelaxDesk 用户名（6–64 个字符）和密码（8–128 个字符）。
3. 保持自动监听，默认端口为 `48200`。点击页面右上方的 **开始共享**。
4. 记下这台电脑的局域网 IP 和端口。共享开始后，可在「登录设置」查看 TLS 指纹。

![Host 连接页。右上方是开始共享，下方连接信息区域包含监听地址、端口和设置登录信息。](docs/images/host-start-sharing.png)

### 2. 在连接端添加电脑

**Windows** 打开 **RelaxDesk Viewer**，便携包运行 `Start-RelaxDesk-Viewer.cmd`。在「远程计算机」点击 **添加计算机**。填写名称、Host 的实际 IP 或域名、端口和登录信息，再点「保存并连接」。例如图中的地址可填 `192.168.1.20`，端口单独填 `48200`。不要把 `auto`、`0.0.0.0` 或 `::` 填进地址栏。

![Viewer 首次打开时的远程计算机页，添加计算机位于工具栏左侧。](docs/images/viewer-add-computer.png)

**Android** 在 Host 点击「连接二维码」，手机打开「添加电脑 → 扫描二维码」。也可以手动填写地址。扫码后仍须登录和授权。

### 3. 核对指纹并授权

通过独立可信渠道取得 Host 显示的完整 SHA-256 指纹，逐字核对，包括换行后的部分。**完全一致才继续，任何一位不同都要取消连接。** 下图使用示例指纹。

<img src="docs/images/viewer-first-fingerprint.png" width="460" alt="Viewer 核对受控端身份对话框。完整指纹可能分两行显示。">

首次连接默认由 Host 用户核对请求设备并批准。若 Host 启用了[身份验证器](docs/design/TOTP-DEVICE-ADMISSION.md)，按提示输入动态码。授权后检查画面和键鼠是否正常。

### 4. 结束连接

关闭 Viewer 的会话窗口即可断开。在 Host 点「断开本次连接」可继续等待下一次连接，点「停止共享」会关闭监听。可随时[撤销设备信任](docs/guides/SESSION-ADMISSION.md)。

## 无人值守

在 Host 的 **设置 → 无人值守** 中选择已信任的 Windows 或 Android 设备，设置有效期、锁屏解锁和开机登录权限。启用登录后恢复与接续后，登录同一 Windows 账户即可在原 Viewer 等待桌面。登录前中继需要更新 Rendezvous 并单独启用。详见[配置、升级和撤销](docs/guides/SERVICE-SETUP-UI.md#无人值守)。

## 常用操作

| 我想做什么 | 从哪里开始 |
| --- | --- |
| 切换全屏或打开菜单 | Windows 按 `Ctrl+Alt+Break` 切换全屏，按 `Ctrl+Alt+Home` 打开[会话菜单](docs/guides/VIEWER-UI.md) |
| 看清代码和表格 | 先试 1:1 显示，按需要选 [H.264 4:4:4 或 RGB 无损](docs/guides/RGB-LOSSLESS-SETTINGS.md)。标准模式在硬件支持时优先 H.265，可回退 H.264 |
| 在两台电脑间传文件 | 在一端资源管理器复制文件或文件夹，在另一端粘贴。文字、图片和 HTML 也可通过剪贴板传递 |
| 把文件发到手机 | Windows 右键「发送到」，手机查看清单再接收。也可[下载已复制的文件或浏览授权目录](docs/guides/ANDROID-VIEWER.md#send-to) |
| 听到远程电脑的声音 | 在会话菜单检查[系统音频](docs/guides/SYSTEM-AUDIO.md)、静音和音量 |
| 自建中转服务器 | `docker pull ghcr.io/nanaminato/relaxdesk-relay:latest`，自动匹配 Linux AMD64 或 ARM64。[配置 HTTPS、数据卷和 Viewer 邀请码](docs/guides/RELAY-DOCKER.md) |
| 从外网连接 | 查看[虚拟组网、转发与设备 ID](docs/guides/REMOTE-ACCESS.md)。首次使用建议先在局域网确认能够正常连接 |
| 排查连接、黑屏或输入问题 | 先看[故障排查](docs/guides/DIAGNOSTICS.md)。管理员窗口和 UAC 的权限要求见[系统服务](docs/guides/SERVICE-SETUP-UI.md) |

控制连接使用 TLS 加密，支持协商 QUIC 视频。普通共享在用户会话中运行，不修改 Windows RDP 组件、许可限制或 UAC 策略。

## 从源码构建

在 Windows x64 上准备 PowerShell 7.2+、[.NET SDK 11.0.100](global.json)、Visual Studio C++ 桌面工具（含 CMake 和 Ninja）以及 Windows SDK 10.0.26100.0 或更新版本。在仓库根目录运行一条命令。

```powershell
./build.ps1
```

Windows 默认连接端为 Avalonia。桌面构建、Viewer ZIP 和安装包只分发 Avalonia，不迁移 WPF 设备库或凭据。需要回退时可从源码单独运行 WPF。

打开 `build/desktop/`，双击 `Start-RelaxDesk-Host.cmd` 或 `Start-RelaxDesk-Viewer.cmd`。请保留同目录中的全部组件。

用 `./build.ps1 -Check` 检查环境，`-Full` 加入 ICE、Opus 与 FFmpeg，`-Test` 构建完整解决方案并测试（需 Node.js 和 npm）。发布 ZIP、安装器或 Android APK 见[统一构建指南](docs/guides/BUILD.md)。

[系统架构](docs/ARCHITECTURE.md) · [路线图](docs/ROADMAP.md) · [性能测试方法](docs/BENCHMARKS.md) · [构建安装包](docs/guides/EXE-INSTALLERS.md#从源码构建标准-relaxpack-安装包)

### 从 IDE 直接启动

打开 [RelaxDesk.sln](RelaxDesk.sln)，选择 Debug。Visual Studio 的[共享启动配置](RelaxDesk.slnLaunch)包含 `Host`、`Viewer (WPF)`、`Viewer (Avalonia)`，以及两组 `Host + Viewer`。选择后按 F5。Rider 可选择对应项目的启动配置。HostShell 会同时构建 Host，开始共享仍需在界面操作。

也可以在仓库根目录任选一条运行。首次调试远程画面前运行 `./scripts/build-native.ps1`。

```powershell
dotnet run --project src/RelaxDesk.Viewer.Desktop  # Avalonia
dotnet run --project src/RelaxDesk.Viewer          # WPF
dotnet run --project src/RelaxDesk.HostShell       # 受控端
```

## 许可证

RelaxDesk 采用 [0BSD（零条款 BSD 许可证）](LICENSE)。第三方组件保留各自的许可证。
