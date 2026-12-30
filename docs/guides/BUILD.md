# 从源码构建 RelaxDesk

## 构建并运行桌面端

在 Windows 10/11 x64 上准备以下工具。打开 **PowerShell 7.2 或更新的 x64 版本**，进入包含 `build.ps1` 的仓库根目录。普通开发允许有未提交的修改。

| 工具 | 安装内容 |
| --- | --- |
| .NET | 按 [global.json](../../global.json) 安装稳定的 x64 SDK 11.0.100，允许同一功能带内更新补丁。运行 WPF 应用需要 .NET 11 Desktop Runtime x64 |
| Visual Studio 或 Build Tools | 在同一安装实例中选择「使用 C++ 的桌面开发」，包含 MSVC x64/x86 和适用于 Windows 的 C++ CMake 工具。脚本通过 `vswhere` 查找 CMake 3.24+ 和 Ninja |
| Windows SDK | 10.0.26100.0 或更高版本，包含 x64 `fxc.exe` 着色器编译器 |

首次还原需要能访问 NuGet 或具备已缓存的依赖。默认开发构建不需要 Android、Node.js、RelaxPack 或驱动工具链。

```powershell
./build.ps1
```

构建完成后，双击下表中的启动器或对应的 EXE。

| 用途 | 输出目录中的启动器 | 可执行文件 |
| --- | --- | --- |
| 被控电脑 | `build/desktop/Start-RelaxDesk-Host.cmd` | `build/desktop/HostUi/RelaxDesk.HostShell.exe` |
| 连接电脑 | `build/desktop/Start-RelaxDesk-Viewer.cmd` | `build/desktop/Viewer/RelaxDesk.Viewer.exe` |

按[首次连接](../../README.md#首次连接)设置登录信息并手动开始共享。构建只检查可执行文件能否启动并读取版本，不会开启桌面共享、安装系统服务或修改防火墙。Host 窗口会从相邻的 `Host/` 目录启动后台程序，请保留整个 `desktop/` 的目录结构。给另一台电脑分发时建议使用角色 ZIP。

## 按目标构建

自建中转服务器请按 [Docker 镜像与部署指南](RELAY-DOCKER.md)单独发布 `RelaxDesk.Rendezvous`。桌面端构建不包含服务端镜像。

| 命令 | 执行内容 | 额外要求 |
| --- | --- | --- |
| `./build.ps1 -Check` | 检查当前目标所需的环境，检查后退出 | 可以与其他选项一起使用，例如 `-Check -Full -Test` |
| `./build.ps1` | 编译原生模块，发布 Host、HostUi、Viewer、Service、ElevatedInput 并检查启动 | 基础工具链 |
| `./build.ps1 -Full` | 为开发目录加入 libjuice、Opus、FFmpeg 共享库和许可文件 | Git，首次准备依赖需要联网 |
| `./build.ps1 -Test` | 生成开发目录、构建解决方案、运行核心集成测试及 WPF 回环测试 | Node.js、npm 和交互式 Windows 桌面 |
| `./build.ps1 -Full -Test` | 运行上述测试并检查完整依赖布局与 ICE 回环候选收集 | 合并以上要求 |
| `./build.ps1 -Package` | 从已提交的干净源码生成 Host 与 Viewer 便携 ZIP 和 SHA-256 | 完整媒体依赖及 Git 工作区 |
| `./build.ps1 -Installer` | 生成角色 ZIP，再构建两个标准 RelaxPack 安装器并校验交付文件 | 同上，另需固定版本的 RelaxPack |
| `./build.ps1 -Android` | 构建可连接 Host 的 ARM64 APK | Android workload、Android SDK 37.0、JDK 21 |
| `./build.ps1 -Android -Full` | 在 APK 中打入预先准备的 ARM64 ICE、QUIC 和 Opus 库 | [Android 原生依赖准备](ANDROID-VIEWER.md#从源码构建) |

所有目标使用 Release。Windows 开发目录和默认角色包依赖 .NET 运行时。发布包内用于系统服务和提权输入的组件沿用单独的部署规则。只有明确需要携带 .NET 运行时的角色包时才给 `-Package` 或 `-Installer` 加 `-SelfContained`。测试、打包、Android 分别运行。

### 开发与测试

默认构建适合局域网登录、画面与输入开发。需要验证 ICE、Opus 或进程内 H.264 4:4:4 时用 `-Full`。基础版与完整版共用 `build/desktop/`，切换时会重新生成完整的目录，不会混入上一版 DLL。

`-Test` 还构建 Relay 管理后台。按 [Angular 锁文件](../../src/RelaxDesk.RelayAdmin/package-lock.json) 准备 Node.js 22.22.3+ 的 22.x、24.15.0+ 的 24.x 或 26 及以上，以及 npm。MSBuild 在首次构建或前端依赖变化时自动执行 `npm ci`。无需全局安装 Angular CLI。

WPF 测试使用回环连接、临时身份和合成画面，检查密码认证、首次批准、设备撤销、视频接收和统计窗口。真实桌面、物理键鼠和 UAC 按[端到端清单](../acceptance/PHYSICAL-ACCEPTANCE.md)另测。只复测已构建的桌面目录可运行 `./scripts/test-desktop-build.ps1`，完整版加 `-Full`。更多 Windows 专项检查见 [verify.ps1](../../scripts/verify.ps1)。

### 依赖与缓存

- 原生 C++ 使用 `build/native/`，Visual Studio 生成器配置失败时会尝试 Ninja。托管项目在 `build/artifacts/` 下按目标复用中间文件。
- 完整构建自动准备固定版本的 Opus、libjuice 与 FFmpeg。已有 Opus 和 libjuice 源码会先检查版本及工作区状态，再增量编译。FFmpeg 每次使用前都会校验 SHA-256。
- FFmpeg 归档和可选的预编译 Opus 默认从 `build/dependencies/` 读取。可传 `-DependencyCacheDirectory` 或设置 `RELAXDESK_DEPENDENCY_CACHE`，参数优先。仅使用可信缓存，预编译 Opus 需要同时提供 `opus-codec/opus.dll` 和 `opus-codec/OPUS-COPYING.txt`。缺少整个 `opus-codec/` 目录时，统一入口会从固定源码构建到 `build/opus/codec/`。
- 指定外部缓存只改变上述两种输入的位置。libjuice、Opus 源码和 RelaxPack 工具检出仍位于仓库的 `build/` 中。

### 打包与分发

发布命令默认以时间戳区分每次输出。以下示例用同一编号关联 ZIP 与安装器。

```powershell
$id = Get-Date -Format 'yyyyMMdd-HHmmss-fff'
./build.ps1 -Installer -BuildId $id
Get-Content "build/installers/$id/SHA256SUMS.txt"
```

`build/packages/<编号>/` 保存两个 ZIP 和对应的 `.sha256`。`build/installers/<编号>/` 保存两个 Setup.exe、`SHA256SUMS.txt` 与 `candidates.json`。已有编号不会覆盖。标准 CI 同样调用根入口。签名、自备工具包、历史 ZIP 和 Inno 回退步骤见[安装包指南](EXE-INSTALLERS.md#从源码构建标准-relaxpack-安装包)。

### Android

**给平板或手机装包前**，先按[真机打包与覆盖安装](ANDROID-VIEWER.md#真机打包与覆盖安装)核对原生库缓存，再运行 `./build.ps1 -Android -Full`。`-Full` 会直接使用已有的库，构建成功仍可能缺少当前 Viewer 调用的函数。安装前检查最终 APK 的导出符号、16 KiB 对齐和签名，安装后逐台核对 SHA-256。

设置 `ANDROID_HOME` 和 `JAVA_HOME`。基础构建会忽略现有的可选原生库，APK 在 `build/artifacts/android/bin/RelaxDesk.Android/release_android-arm64/`。完整构建使用 `build/android-native/arm64-v8a/`，输出到 `build/arm64-ice-package/bin/RelaxDesk.Android/release_android-arm64/`。两种构建都跳过本地合成媒体素材，成功时打印签名 APK 的完整路径。发布签名和真机验证单独进行。

## 常见问题

| 现象 | 处理方式 |
| --- | --- |
| 缺少命令或 SDK | 在仓库根目录用 `pwsh` 运行 `./build.ps1 -Check`，附上要执行的选项。检查会列出缺少的组件 |
| CMake 找不到工具或 SDK | 用 Visual Studio Installer 补齐 C++ CMake 工具及 Windows SDK。切换工具链后若缓存仍指向旧路径，移走对应的原生构建目录再运行 |
| 发布目录正被占用或存在额外文件 | 关闭从 `build/desktop/` 运行的程序。将自行添加或改过的文件移到其他目录，必要时保留整个旧目录再重建 |
| 下载失败或缓存校验失败 | 检查网络及缓存文件名，替换损坏的归档。源码检出有改动时先保留本地修改，再提供干净的固定版本 |
| 角色包要求干净的工作区 | 检查 `git status --short`。开发中可以直接使用默认命令或 `-Full` |
| 自动化测试失败 | 查看 `build/logs/` 下对应的构建日志，按失败阶段复测。测试会打开临时 WPF 窗口，需要可交互的 Windows 会话 |
