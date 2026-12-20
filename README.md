# RelaxDesk

> 语言：简体中文 | [English (Archive)](README-en.md)

**面向 Windows 10/11 家庭版（Home）的高性能开源远程桌面控制工具。**

RelaxDesk 用于在像素级别远程共享并控制**当前物理桌面**，致力于在日常办公场景下提供接近微软远程桌面（MSTSC）的响应体验——无需升级 Windows 专业版，无需开启微软 RDP 服务，也不修改任何 Windows 系统文件。

> **当前状态**：实验版。核心采集、硬件 H.264 编解码、TLS 加密传输、剪贴板、文件传输、系统音频与安装包流程已实现并通过自动化契约测试；真实 Windows Home 双机物理环境、显卡驱动兼容性与管理员服务部署仍需在目标硬件上持续验收。

---

## 核心特性

- **物理桌面共享**：直接控制当前登录的 Windows 交互式桌面，不创建独立的 RDP 登录会话。
- **低延迟画面与 HDR 适配**：支持 DXGI Desktop Duplication / Windows Graphics Capture（HDR 屏幕自动使用 FP16 采集并做 SDR 映射）与 Media Foundation 硬件编解码。Windows 和 Android 的标准画面模式在两端具备相应硬件能力时尝试 H.265，失败时自动回退 H.264，采集保留 GDI 兼容回退。
- **原生化连接体验**：连接端（Viewer）启动后显示本机保存的远程计算机，支持搜索、收藏、最近连接、卡片和列表视图。独立会话窗口提供顶部 Fluent 风格连接栏、多显示器切换、自适应缩放 / 1:1 物理像素 / 自定义缩放与平移，以及本地输入法文字提交。
- **手机文件传输**。连接 Android 后可从 Windows 资源管理器右键「发送到」、复制文件后用手机下载，或在手机浏览已授权的传输目录。支持多选文件夹、后台传输和暂停续传。详见[手机文件传输操作](docs/guides/ANDROID-VIEWER.md#send-to)。
- **外观主题**：Windows 连接端、受控端和 Android 可在「设置 → 外观主题」选择明亮、黑暗、林间绿或蜜桃粉。主题会即时应用到操作界面和会话工具栏，并保存在本机。Android 也支持跟随系统。
- **完整办公能力**：
  - 文本、图片、HTML 与**文件剪贴板**（支持资源管理器直接复制粘贴文件）。
  - 文件通过资源管理器复制粘贴，后台独立传输，不提供文件浏览器或传输面板。
  - 连接后可用的系统音频（WASAPI 混音输出），支持静音与音量调节。
- **安全优先**：
  - 强制 **TCP + TLS** 端到端加密（禁止明文回退），可选 **QUIC (UDP + TLS)** 视频通道。
  - 基于被控端用户名/密码、TLS 证书指纹核对与首次连接本机显式审批；受信任设备可随时在被控端撤销。
  - [登录防爆破与单会话接管](docs/guides/SESSION-ADMISSION.md)：受信任设备可显式接管，首次连接仍需 Host 本机批准。
  - 最小权限边界：常规共享运行在普通用户权限下，不绕过 UAC 安全桌面，不修改系统安全策略。

---

## 快速开始

RelaxDesk 将**被控端（Host）**与**连接端（Viewer）**拆分为独立安装包/便携包，无需在目标机安装 .NET SDK。

![首次连接流程：Host 开始共享，Viewer 添加计算机，核对完整 SHA-256 指纹，再按 Host 策略批准或输入动态码](docs/images/first-connection.png)

### 1. 被控端（Host）

1. 运行被控端安装程序（桌面/开始菜单名称为 `RelaxDesk Host`），或解压便携包后双击 `Start-RelaxDesk-Host.cmd`。
2. 在「连接」页设置登录用户名（6–64 字符）与密码（8–128 字符）。
3. 使用默认的自动监听（IPv4 与 IPv6 可用时启用），或选择指定的本机监听 IP。默认端口为 `48200`，点击**开始共享**后生效。
4. 通过独立可信渠道将 Host 的 SHA-256 指纹交给 Viewer。首次有新设备连接时，在本机弹窗中批准。也可在停止共享后，从「设置 → 身份验证器设置」启用 [TOTP 动态码授权](docs/design/TOTP-DEVICE-ADMISSION.md)。

![RelaxDesk Host 的「连接」页，红框标出「连接信息」下方的「开始共享」按钮](docs/images/host-start-sharing.png)

详细步骤见 [被控端使用说明](packaging/roles/HOST.zh-CN.md)。

### 2. 连接端（Viewer）

1. 运行连接端安装程序（桌面/开始菜单名称为 `RelaxDesk Viewer`），或解压便携包后双击 `Start-RelaxDesk-Viewer.cmd`。
2. 点击「添加计算机」，输入名称、域名或 IP、端口（默认 `48200`）以及用户名和密码。可以仅保存，或立即「保存并连接」。勾选「记住我的凭据」可用 Windows 凭据管理器保存密码。连接时的密码弹窗也可以勾选「记住我的凭据」，该弹窗提交的密码只在连接成功后保存。

![RelaxDesk Viewer 的「远程计算机」页，红框标出工具栏左侧的「添加计算机」按钮](docs/images/viewer-add-computer.png)

3. 之后点击已保存的计算机即可连接。首次连接时，通过独立可信渠道核对显示的完整 SHA-256 指纹，并等待被控端本机批准或输入身份验证器动态码。需要保留设备信任时，按被控端策略选择「记住此设备」。

首次连接时，将红框内的完整指纹与 Host「登录设置」中的 TLS 指纹逐字核对。完全一致才点击「继续」，不一致时点「取消」。下图使用示例指纹。

![Viewer 首次连接的 TLS 指纹核对弹窗，红框标出完整指纹的位置，下方有「继续」和「取消」按钮](docs/images/viewer-first-fingerprint.png)

详细步骤见 [连接端使用说明](packaging/roles/VIEWER.zh-CN.md)。

---

## 公网 / 异地远程连接

RelaxDesk 默认面向局域网（LAN）直连，不依赖中心账号系统。如需从外部网络访问家里的电脑，推荐以下两种方式（完整说明与进阶配置见 [公网与异地远程访问配置指南](docs/guides/REMOTE-ACCESS.zh-CN.md)）：

### 方式一：Tailscale / ZeroTier 虚拟组网（推荐）

在两端安装并登录同一 Tailscale 或 ZeroTier 网络后，直接使用虚拟局域网 IP 和端口 `48200` 连接即可。无需暴露公网端口，支持 P2P 直连及 QUIC (UDP) 加速。

### 方式二：使用 frpc 内网穿透（自有公网服务器）

RelaxDesk 的控制、视频、文件、剪贴板与音频复用单个 TCP 端口（默认 `48200`），仅需配置一条 `tcp` 代理即可（端到端 TLS 加密依然生效，QUIC UDP 会自动回退到 TCP+TLS）：

```toml
# 被控端 frpc.toml 示例（frp v0.52+）
serverAddr = "your.server.example.com"
serverPort = 7000

auth.method = "token"
auth.token = "replace-with-your-frps-token"

[[proxies]]
name = "relaxdesk-tcp"
type = "tcp"
localIP = "127.0.0.1"
localPort = 48200
remotePort = 48200
```

> 如不希望在公网服务器开放端口，建议使用 `frp` 的 **STCP 模式**，详见 [docs/guides/REMOTE-ACCESS.zh-CN.md](docs/guides/REMOTE-ACCESS.zh-CN.md)。

---

## 非目标（Non-goals）

- 不重新实现 MSTSC/RDP，不创建独立 Windows RDP 会话。
- 不修改 `termsrv.dll`，不使用 RDP Wrapper，不绕过 Windows 许可或会话限制。
- 不禁用 UAC 安全桌面，不提供无鉴权/隐蔽远控。
- 不在缺乏实测数据的前提下承诺固定帧率、带宽或延迟指标。

---

## 从源码构建

环境要求：Windows x64、已固定版本 `.NET SDK 11.0.100`、Windows SDK `10.0.26100.0` 或更新版本，以及 C++20 原生构建工具链。

```powershell
# 1. 构建原生图形与编解码模块
./scripts/build-native.ps1

# 2. 构建解决方案
dotnet build RelaxDesk.sln -c Release

# 3. 运行自动化测试
dotnet run --project src/RelaxDesk.Tests -c Release
```

---

## 相关文档

[完整文档导航](docs/README.md)

- **用户与部署**
  - [公网与异地远程访问配置指南](docs/guides/REMOTE-ACCESS.zh-CN.md)
  - [被控端使用说明](packaging/roles/HOST.zh-CN.md) / [连接端使用说明](packaging/roles/VIEWER.zh-CN.md)
  - [独立 EXE 安装包说明](docs/guides/EXE-INSTALLERS.md) / [从源码构建 EXE 安装包](docs/guides/EXE-INSTALLERS.md#从源码构建-exe-安装包) / [系统服务设置 UI](docs/guides/SERVICE-SETUP-UI.md)
  - [近期性能实测与限制](benchmarks/README.md)
  - [弱网快速恢复机制](docs/design/WEAK-NETWORK-RECOVERY.md)
  - [弱网与 MSTSC 对比测试指南](docs/benchmarks/WEAK-NETWORK-TESTING.md)
- **架构与项目说明**
  - [Architecture](docs/ARCHITECTURE.md) / [Roadmap](docs/ROADMAP.md) / [Benchmark Plan](docs/BENCHMARKS.md)
  - [MSTSC 对照与配置面提升建议](docs/benchmarks/MSTSC-COMPARISON.md)
  - [旧版英文 README 归档](README-en.md)

---

## 许可证

RelaxDesk 采用 [0BSD（零条款 BSD 许可证）](LICENSE)。第三方组件保留各自的许可证。
