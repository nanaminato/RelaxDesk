# Windows 安装、升级与卸载

Host 与 Viewer 使用独立的 Windows x64 包：`RelaxDesk-Host-Setup-x64.exe` 和 `RelaxDesk-Viewer-Setup-x64.exe`。日常包需要目标机安装 .NET 11 Desktop Runtime（x64）。正式发布用自包含包，目标机无需另装 .NET。两个包都随附 FFmpeg，应用从自身目录自动识别。源码构建要求见[项目 README](../README.md)。

安装向导和错误提示内建英语、简体中文、日语、法语和西班牙语；系统语言匹配时自动选择，否则显示语言选择页。桌面与开始菜单快捷方式使用全球通用的英文名称 `RelaxDesk Host` 和 `RelaxDesk Viewer`，不随安装语言改变，避免同一应用因切换语言产生多个入口。

## 安装

1. 运行需要的角色安装器，按向导完成安装。默认目录为当前用户的 `%LOCALAPPDATA%\Programs\RelaxDesk\Host` 或 `Viewer`。
2. 从桌面或开始菜单的 `RelaxDesk Host` / `RelaxDesk Viewer` 打开对应应用。支持该功能的 Viewer 安装器还会注册 `rdesk`，可在 Win+R 中输入运行；便携 ZIP 不注册此命令。
3. 设置 Host 登录信息并开始共享，再由 Viewer 连接。首次设备需要 Host 本机批准，受信任设备仍需密码。

两个角色可并存、分别卸载。普通应用安装不自动安装系统服务、开启桌面共享或添加防火墙规则。系统服务由 Host 内的[服务设置](SERVICE-SETUP-UI.md)单独管理。

便携包请完整解压，使用 `Start-RelaxDesk-Host.cmd` 或 `Start-RelaxDesk-Viewer.cmd` 启动，并阅读包内 `README.txt`（英文）或 `README.zh-CN.txt`（中文）；不要只复制 EXE。使用来源可信、版本匹配的两端程序，并检查发布包提供的版本与校验信息。

## 升级与卸载

关闭对应程序后安装新版本或重新安装。文件被占用、被修改或收据不匹配时先检查提示，不要强制覆盖未知文件。配置、设备信任、日志等数据与程序目录分开，卸载应用不意味着清空全部个人数据。

从旧的中文快捷方式版本升级时，安装器会在确认旧快捷方式指向本次安装目录后将其移除，避免旧版本文件清理后留下失效入口；不指向本安装目录的快捷方式不会被改动。

在 Windows“应用和功能”中按角色卸载。不再使用系统服务时，先在 Host 中明确卸载服务，再卸载 Host 应用；卸载普通应用不会代替机器级服务维护。

## 从源码构建 EXE 安装包

在 Windows x64 构建机的 PowerShell 中，从仓库根目录执行。准备 README 所列的 .NET SDK 和 C++20 工具链。两个打包脚本都要求当前提交已提交且工作区干净（`git status --short` 无输出）。便携包和安装器必须基于同一个提交。

### 准备 Inno Setup 7.1.1

打包前先找本机已有的 Inno Setup 7.1.1。可以用 `Get-Command ISCC.exe -ErrorAction SilentlyContinue` 查 PATH，再查看上次打包使用的目录、`C:\Program Files\Inno Setup 7` 或自定义工具目录，例如 `C:\Tools\Inno Setup 7`。找到符合下述校验要求的目录后，直接传给 `-CompilerDirectory`。同一台构建机可以重复使用这份安装，打包脚本每次都会校验编译器。

本机找不到符合要求的编译器时，再从 [Inno Setup 官方下载页](https://jrsoftware.org/inno-setup/downloads) 获取 7.1.1 x64，或从 [官方 7.1.1 发布页](https://github.com/jrsoftware/issrc/releases/tag/is-7_1_1) 的 Assets 选择 `innosetup-7.1.1-x64.exe`。直链返回 404 时，从发布页重新找到该资源。下载后先按[官方验签说明](https://jrsoftware.org/inno-setup/downloads/verify)核对发布者和签名，再安装到构建机上的指定目录。[CI 工作流](../.github/workflows/session-admission-preview.yml)包含固定下载 SHA-256、验签和便携安装的完整示例。

将 `$compiler` 设为同时包含 `ISCC.exe` 和 `license.txt` 的目录。打包脚本会检查 `ISCC.exe --version` 为 `7.1.1`，且其 Authenticode 签名状态为 `Valid`、签名主体匹配 `Pyrsys B.V.`。如果当前环境无法获取通过校验的编译器，可以单独生成便携 ZIP，并说明 EXE 打包卡在编译器获取或验签。

### 生成 Host 和 Viewer

```powershell
$compiler = 'C:\Tools\Inno Setup 7' # 替换为实际目录
$rev = git rev-parse --short HEAD
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$roles = "build/roles-$rev-$stamp"
$installers = "build/installers-$rev-$stamp"

.\scripts\package-roles.ps1 -OutputDirectory $roles
.\scripts\package-exe-installers.ps1 -RoleDirectory $roles -CompilerDirectory $compiler -OutputDirectory $installers
```

Host 和 Viewer 角色包默认构建并包含 libjuice 1.7.6。两份包的清单都记录 DLL 的 SHA-256，并附上许可证及固定源码版本。包验证会分别从解包目录运行 `--ice-runtime-check`，通过各自的 DLL 收集一个回环候选。`-SkipIce` 可关闭 ICE 打包。

.NET 依赖模式为默认设置。正式发布时给第一条命令加 `-SelfContained`，让 Host 和 Viewer 携带 .NET 运行时。Host 的特权服务和输入辅助进程按现有部署契约始终携带自己的运行时。第一步生成两个便携 ZIP 和对应的 `.sha256` 文件。已有同一提交的两个 ZIP 和校验文件时，可以把 `$roles` 指向该目录并直接做第二步。两个输出路径都必须是 `build/` 下尚不存在的目录。打包失败后重试时使用新的输出路径。

第一个脚本会缓存并校验 FFmpeg 9.1 Essentials ZIP。离线构建可用 `-FfmpegArchive` 指定同一归档。FFmpeg 的许可证和构建说明随包附带。公开分发时还需安排可获得与该二进制对应的完整源码，参考 [FFmpeg 许可说明](https://ffmpeg.org/legal.html)。

第二步生成 `RelaxDesk-Host-Setup-x64.exe`、`RelaxDesk-Viewer-Setup-x64.exe`、各自的 `.sha256` 文件和 `installers.json`。交付时用 `installers.json` 核对版本、源码提交和 SHA-256。编译器的签名与产物的签名是两回事，当前脚本生成的 EXE 标记为 `UNSIGNED_EXPERIMENTAL`。

仅验证编译时，在第二条命令加 `-CheckOnly`，此时输出 `compile-check.json`。要验证安装、升级和卸载，可在专用测试账号下用 PowerShell 7 执行下列命令。测试会操作当前用户的应用条目、快捷方式和 Viewer 的 Win+R 命令，结果写入测试目录的 `result.json`。

```powershell
.\scripts\test-exe-installers.ps1 -InstallerDirectory $installers -OutputDirectory "build/installer-test-$rev-$stamp" -RunUserIntegration -SkipMachineServicePreview
```

## C# 专用安装器预研

状态为待排期。现阶段发布继续使用上面的 Inno Setup 流程。

第一轮拟新增一个 C# 安装器项目，复用 `package-roles.ps1` 生成的 Host 和 Viewer ZIP，分别嵌入对应的 ZIP、SHA-256、角色、版本和 Git 提交号，发布为两个自包含的 Windows x64 EXE。安装器先校验内嵌 ZIP，再解压到当前用户安装目录下的临时目录，检查路径越界、重复条目和包内文件哈希。校验完成后放入版本目录，创建桌面和开始菜单快捷方式。检测到已有 Inno 安装时，提示用户并退出。

第一轮验收是在干净的 Windows 测试账号中，用同一提交的 ZIP 生成两个 EXE，分别完成首次安装并通过快捷方式启动 Host 和 Viewer。记录构建命令、产物 SHA-256 和实测结果。

正式接替前再实现并验证同角色并发安装保护、文件占用处理、升级中断恢复、卸载和旧 Inno 版本迁移。卸载按安装收据清理并保留配置、设备信任和日志。还需补齐“已安装的应用”条目、Viewer 的 Win+R `rdesk` 命令及多语言支持，并在 Windows 10/11 Home 验证安装、升级和卸载。系统服务仍由 Host 管理。

## 发行限制

当前仍为实验版，代码签名、SmartScreen、不同 Home 设备和真实服务部署需分别确认，不把安装器自动化当作完整发行验收。旧候选包路径、哈希和逐次安装记录已移除；历史版本可从 Git 历史追溯。
